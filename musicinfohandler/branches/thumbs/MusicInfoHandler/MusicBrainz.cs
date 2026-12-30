using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using MediaPortal.GUI.Library;
using MediaPortal.Music.Database;

namespace MusicInfoHandler
{
  public class MusicBrainzArtistMatch
  {
    public string Id = string.Empty;
    public string Name = string.Empty;
    public string SortName = string.Empty;
    public string Type = string.Empty;
    public string Country = string.Empty;
    public string Area = string.Empty;
    public string Disambiguation = string.Empty;
    public double Score;

    public string DisplayName
    {
      get
      {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(Type))
        {
          parts.Add(Type);
        }
        if (!string.IsNullOrEmpty(Country))
        {
          parts.Add(Country);
        }
        if (!string.IsNullOrEmpty(Disambiguation))
        {
          parts.Add(Disambiguation);
        }
        if (parts.Count == 0)
        {
          return Name;
        }
        return Name + " (" + string.Join(", ", parts.ToArray()) + ")";
      }
    }
  }

  public class MusicBrainzAlbumMatch
  {
    public string Id = string.Empty;
    public string Title = string.Empty;
    public string PrimaryType = string.Empty;
    public List<string> SecondaryTypes = new List<string>();
    public string FirstReleaseDate = string.Empty;
    public double Score;

    public string DisplayName
    {
      get
      {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(PrimaryType))
        {
          parts.Add(PrimaryType);
        }
        foreach (var secondary in SecondaryTypes)
        {
          parts.Add(secondary);
        }
        string year = FirstYearText(FirstReleaseDate);
        if (year.Length > 0)
        {
          parts.Add(year);
        }
        if (parts.Count == 0)
        {
          return Title;
        }
        return Title + " (" + string.Join(", ", parts.ToArray()) + ")";
      }
    }

    public static string FirstYearText(string date)
    {
      if (string.IsNullOrEmpty(date) || date.Length < 4)
      {
        return string.Empty;
      }
      for (int i = 0; i < 4; i++)
      {
        if (!char.IsDigit(date[i]))
        {
          return string.Empty;
        }
      }
      return date.Substring(0, 4);
    }
  }

  /// <summary>
  /// Queries the MusicBrainz web service (ws/2) and builds the same ArtistInfo/AlbumInfo
  /// structures the AllMusic scraper used to supply.
  /// </summary>
  public static class MusicBrainzGrabber
  {
    private const string BaseUrl = "https://musicbrainz.org/ws/2/";
    private const string UserAgent = "MediaPortal-MusicInfoHandler/2.1 ( https://forum.team-mediaportal.com )";
    private const int MaxRequestAttempts = 15;
    private const int RetryBudgetMs = 45000;
    private const int RequestTimeoutMs = 15000;
    private const int MinRequestIntervalMs = 1100;
    private static readonly object RateLimitLock = new object();
    private static DateTime _lastRequestUtc = DateTime.MinValue;
    // Set only on background lookup threads; GUI lookups keep this null and are never stopped.
    [ThreadStatic] internal static WebLookup CurrentLookup;
    private const int MaxReleaseGroupPages = 11;
    private const int MaxListEntries = 100;
    private const int MaxWikiImageWidth = 4096;

    private static readonly object ResolveLock = new object();
    private static readonly Dictionary<string, MusicBrainzArtistMatch> ResolvedArtists =
      new Dictionary<string, MusicBrainzArtistMatch>(StringComparer.OrdinalIgnoreCase);

    #region Search

    /// <summary>
    /// Searches MusicBrainz artists by name and returns the ranked candidates.
    /// </summary>
    public static List<MusicBrainzArtistMatch> SearchArtists(string artistName)
    {
      var matches = new List<MusicBrainzArtistMatch>();
      if (string.IsNullOrEmpty(artistName) || artistName.Trim().Length == 0)
      {
        return matches;
      }

      foreach (string candidate in GetArtistSearchVariants(artistName.Trim()))
      {
        string query = "artist:\"" + EscapePhrase(candidate) + "\"";
        string url = BaseUrl + "artist/?query=" + Uri.EscapeDataString(query) + "&fmt=json&limit=8";
        string error;
        string json = HttpGet(url, out error);
        if (json == null)
        {
          Log.Debug("MusicInfoHandler: MusicBrainz artist search for '{0}' failed: {1}", candidate, error);
          continue;
        }
        int found = 0;
        try
        {
          var root = ParseJsonObject(json);
          foreach (var item in GetObjects(root, "artists"))
          {
            matches.Add(ParseArtistMatch(item));
            found++;
          }
        }
        catch (Exception ex)
        {
          Log.Debug("MusicInfoHandler: MusicBrainz artist search response for '{0}' not readable: {1}", candidate, ex.Message);
        }
        Log.Debug("MusicInfoHandler: MusicBrainz artist search '{0}': {1} result(s)", candidate, found);
        if (found > 0)
        {
          break;
        }
      }

      return RankArtistMatches(artistName, matches);
    }

    /// <summary>
    /// Sorts artist candidates so exact name matches come first, then by score.
    /// </summary>
    public static List<MusicBrainzArtistMatch> RankArtistMatches(string artistName, IEnumerable<MusicBrainzArtistMatch> matches)
    {
      var list = new List<MusicBrainzArtistMatch>(matches);
      string wanted = NormalizeName(artistName);
      list.Sort(delegate(MusicBrainzArtistMatch a, MusicBrainzArtistMatch b)
      {
        int ax = IsExactArtistNormalized(wanted, a) ? 0 : 1;
        int bx = IsExactArtistNormalized(wanted, b) ? 0 : 1;
        if (ax != bx)
        {
          return ax.CompareTo(bx);
        }
        int score = b.Score.CompareTo(a.Score);
        if (score != 0)
        {
          return score;
        }
        return string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
      });
      return list;
    }

    public static bool IsExactArtistName(string artistName, MusicBrainzArtistMatch match)
    {
      if (match == null)
      {
        return false;
      }
      return IsExactArtistNormalized(NormalizeName(artistName), match);
    }

    private static bool IsExactArtistNormalized(string normalizedName, MusicBrainzArtistMatch match)
    {
      if (normalizedName.Length == 0 || match == null)
      {
        return false;
      }
      return string.Equals(normalizedName, NormalizeName(match.Name), StringComparison.Ordinal) ||
             string.Equals(normalizedName, NormalizeName(match.SortName), StringComparison.Ordinal);
    }

    /// <summary>
    /// Resolves an artist name without user interaction. Returns null when there is no
    /// unambiguous candidate (more than one exact match or more than one result).
    /// </summary>
    public static MusicBrainzArtistMatch ResolveArtist(string artistName, out bool ambiguous)
    {
      ambiguous = false;
      string key = NormalizeName(artistName);
      if (key.Length == 0)
      {
        return null;
      }
      lock (ResolveLock)
      {
        MusicBrainzArtistMatch cached;
        if (ResolvedArtists.TryGetValue(key, out cached))
        {
          return cached;
        }
      }

      var matches = SearchArtists(artistName);
      var exact = FilterExactArtists(artistName, matches);
      MusicBrainzArtistMatch selected = null;
      if (exact.Count == 1)
      {
        selected = exact[0];
      }
      else if (exact.Count == 0 && matches.Count == 1)
      {
        selected = matches[0];
      }
      else if (matches.Count > 0)
      {
        ambiguous = true;
      }
      if (selected != null)
      {
        lock (ResolveLock)
        {
          ResolvedArtists[key] = selected;
        }
      }
      return selected;
    }

    public static List<MusicBrainzArtistMatch> FilterExactArtists(string artistName, IEnumerable<MusicBrainzArtistMatch> matches)
    {
      var list = new List<MusicBrainzArtistMatch>();
      string wanted = NormalizeName(artistName);
      foreach (var match in matches)
      {
        if (IsExactArtistName(wanted, match))
        {
          list.Add(match);
        }
      }
      return list;
    }

    /// <summary>
    /// Searches release groups (albums, singles, compilations) of an artist by title.
    /// </summary>
    public static List<MusicBrainzAlbumMatch> SearchAlbums(string artistMbid, string albumTitle)
    {
      var matches = new List<MusicBrainzAlbumMatch>();
      if (string.IsNullOrEmpty(artistMbid) || string.IsNullOrEmpty(albumTitle) || albumTitle.Trim().Length == 0)
      {
        return matches;
      }

      string query = "releasegroup:\"" + EscapePhrase(albumTitle.Trim()) + "\" AND arid:" + artistMbid;
      string url = BaseUrl + "release-group?query=" + Uri.EscapeDataString(query) + "&fmt=json&limit=10";
      string error;
      string json = HttpGet(url, out error);
      if (json == null)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz album search for '{0}' failed: {1}", albumTitle, error);
        return matches;
      }
      try
      {
        var root = ParseJsonObject(json);
        foreach (var item in GetObjects(root, "release-groups"))
        {
          matches.Add(ParseAlbumMatch(item));
        }
      }
      catch (Exception ex)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz album search response for '{0}' not readable: {1}", albumTitle, ex.Message);
        return matches;
      }
      Log.Debug("MusicInfoHandler: MusicBrainz album search '{0}': {1} result(s)", albumTitle, matches.Count);
      return RankAlbumMatches(albumTitle, matches);
    }

    public static List<MusicBrainzAlbumMatch> RankAlbumMatches(string albumTitle, IEnumerable<MusicBrainzAlbumMatch> matches)
    {
      var list = new List<MusicBrainzAlbumMatch>(matches);
      string wanted = NormalizeName(albumTitle);
      list.Sort(delegate(MusicBrainzAlbumMatch a, MusicBrainzAlbumMatch b)
      {
        int ax = IsExactAlbumNormalized(wanted, a) ? 0 : 1;
        int bx = IsExactAlbumNormalized(wanted, b) ? 0 : 1;
        if (ax != bx)
        {
          return ax.CompareTo(bx);
        }
        int typeA = TypeRank(a);
        int typeB = TypeRank(b);
        if (typeA != typeB)
        {
          return typeA.CompareTo(typeB);
        }
        int score = b.Score.CompareTo(a.Score);
        if (score != 0)
        {
          return score;
        }
        int date = String.CompareOrdinal(a.FirstReleaseDate ?? string.Empty, b.FirstReleaseDate ?? string.Empty);
        if (date != 0)
        {
          return date;
        }
        return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
      });
      return list;
    }

    public static bool IsExactAlbumTitle(string albumTitle, MusicBrainzAlbumMatch match)
    {
      if (match == null)
      {
        return false;
      }
      return IsExactAlbumNormalized(NormalizeName(albumTitle), match);
    }

    private static bool IsExactAlbumNormalized(string normalizedTitle, MusicBrainzAlbumMatch match)
    {
      if (normalizedTitle.Length == 0 || match == null)
      {
        return false;
      }
      return string.Equals(normalizedTitle, NormalizeName(match.Title), StringComparison.Ordinal);
    }

    public static List<MusicBrainzAlbumMatch> FilterExactAlbums(string albumTitle, IEnumerable<MusicBrainzAlbumMatch> matches)
    {
      var list = new List<MusicBrainzAlbumMatch>();
      string wanted = NormalizeName(albumTitle);
      foreach (var match in matches)
      {
        if (IsExactAlbumTitle(wanted, match))
        {
          list.Add(match);
        }
      }
      return list;
    }

    private static int TypeRank(MusicBrainzAlbumMatch match)
    {
      if (match == null)
      {
        return 9;
      }
      if (match.SecondaryTypes.Count == 0)
      {
        if (string.Equals(match.PrimaryType, "Album", StringComparison.OrdinalIgnoreCase))
        {
          return 0;
        }
        if (string.Equals(match.PrimaryType, "EP", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(match.PrimaryType, "Single", StringComparison.OrdinalIgnoreCase))
        {
          return 1;
        }
      }
      return 2;
    }

    #endregion

    #region Artist info

    public static ArtistInfo GetArtistInfo(string artistMbid)
    {
      if (string.IsNullOrEmpty(artistMbid))
      {
        return null;
      }
      string url = BaseUrl + "artist/" + Uri.EscapeDataString(artistMbid) + "?inc=genres+tags+url-rels+instrument-rels&fmt=json";
      string error;
      string json = HttpGet(url, out error);
      if (json == null)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz artist lookup {0} failed: {1}", artistMbid, error);
        return null;
      }

      Dictionary<string, object> root;
      try
      {
        root = ParseJsonObject(json);
      }
      catch (Exception ex)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz artist lookup {0} not readable: {1}", artistMbid, ex.Message);
        return null;
      }

      var info = new ArtistInfo();
      info.Artist = GetText(root, "name");
      info.Born = BuildFormationText(root);
      info.YearsActive = BuildYearsActive(root);
      var genres = GetTopNames(root, "genres", 5);
      info.Genres = string.Join(", ", genres.ToArray());
      info.Styles = BuildTagStyles(root, "tags", genres);
      info.Instruments = BuildInstruments(root);
      info.Tones = string.Empty;

      var wiki = FindWikipediaSummary(root);
      if (wiki != null)
      {
        info.AMGBio = wiki.Bio;
        info.Image = wiki.Image;
      }

      var groups = GetReleaseGroups(artistMbid);
      FillDiscography(info, groups);

      Log.Info("MusicInfoHandler: MusicBrainz artist info for {0}: {1} genre(s), {2} release group(s), bio {3}",
        info.Artist, genres.Count, groups.Count, info.AMGBio.Length > 0 ? "yes" : "no");
      return info;
    }

    private static string BuildFormationText(Dictionary<string, object> artist)
    {
      string type = GetText(artist, "type");
      var lifeSpan = GetObject(artist, "life-span");
      string begin = GetText(lifeSpan, "begin");
      string area = GetNestedName(artist, "begin-area");
      if (area.Length == 0)
      {
        area = GetNestedName(artist, "area");
      }
      string verb = "Formed";
      if (string.Equals(type, "Person", StringComparison.OrdinalIgnoreCase))
      {
        verb = "Born";
      }
      else if (string.Equals(type, "Orchestra", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(type, "Choir", StringComparison.OrdinalIgnoreCase))
      {
        verb = "Founded";
      }
      var parts = new List<string>();
      if (begin.Length > 0)
      {
        parts.Add(verb + " " + begin);
      }
      if (area.Length > 0)
      {
        parts.Add(area);
      }
      return string.Join(", ", parts.ToArray());
    }

    private static string BuildYearsActive(Dictionary<string, object> artist)
    {
      var lifeSpan = GetObject(artist, "life-span");
      string beginYear = MusicBrainzAlbumMatch.FirstYearText(GetText(lifeSpan, "begin"));
      if (beginYear.Length == 0)
      {
        return string.Empty;
      }
      string endYear = MusicBrainzAlbumMatch.FirstYearText(GetText(lifeSpan, "end"));
      return beginYear + " - " + (endYear.Length > 0 ? endYear : "present");
    }

    private static string BuildTagStyles(Dictionary<string, object> root, string key, List<string> genres)
    {
      var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var g in genres)
      {
        excluded.Add(g.Trim());
      }
      var names = GetTopNames(root, key, 25);
      var styles = new List<string>();
      foreach (var name in names)
      {
        string trimmed = name.Trim();
        if (trimmed.Length == 0 || excluded.Contains(trimmed) || char.IsDigit(trimmed[0]))
        {
          continue;
        }
        styles.Add(trimmed);
        if (styles.Count >= 10)
        {
          break;
        }
      }
      return string.Join(", ", styles.ToArray());
    }

    private static string BuildInstruments(Dictionary<string, object> artist)
    {
      var names = new List<string>();
      foreach (var relation in GetObjects(artist, "relations"))
      {
        if (!string.Equals(GetText(relation, "type"), "instrument", StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }
        string name = GetNestedName(relation, "instrument");
        if (name.Length == 0)
        {
          continue;
        }
        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
          names.Add(name);
        }
        if (names.Count >= 10)
        {
          break;
        }
      }
      return string.Join(", ", names.ToArray());
    }

    private class WikiData
    {
      public string Bio = string.Empty;
      public string Image = string.Empty;
    }

    private static WikiData FindWikipediaSummary(Dictionary<string, object> artist)
    {
      string preferred = string.Empty;
      string english = string.Empty;
      string other = string.Empty;
      foreach (var relation in GetObjects(artist, "relations"))
      {
        if (!string.Equals(GetText(relation, "type"), "wikipedia", StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }
        var url = GetObject(relation, "url");
        string resource = GetText(url, "resource");
        if (resource.Length == 0)
        {
          continue;
        }
        Uri uri;
        if (!Uri.TryCreate(resource, UriKind.Absolute, out uri))
        {
          continue;
        }
        string host = uri.Host.ToLowerInvariant();
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            (!host.EndsWith(".wikipedia.org", StringComparison.Ordinal) &&
             !string.Equals(host, "wikipedia.org", StringComparison.Ordinal)))
        {
          continue;
        }
        string[] labels = host.Split('.');
        if (labels.Length != 3 || labels[1] != "wikipedia" || labels[2] != "org")
        {
          continue;
        }
        if (labels[0] == "de")
        {
          preferred = resource;
        }
        else if (labels[0] == "en" && english.Length == 0)
        {
          english = resource;
        }
        else if (labels[0] != "de" && labels[0] != "en" && other.Length == 0)
        {
          other = resource;
        }
      }
      string wikiUrl = preferred.Length > 0 ? preferred : (english.Length > 0 ? english : other);
      if (wikiUrl.Length == 0)
      {
        return null;
      }
      Uri wikiUri;
      if (!Uri.TryCreate(wikiUrl, UriKind.Absolute, out wikiUri))
      {
        return null;
      }
      string title = Uri.UnescapeDataString(wikiUri.AbsolutePath);
      const string prefix = "/wiki/";
      if (!title.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
      {
        return null;
      }
      title = title.Substring(prefix.Length);
      string restUrl = "https://" + wikiUri.Host + "/api/rest_v1/page/summary/" + Uri.EscapeDataString(title);
      string error;
      string json = HttpGet(restUrl, out error);
      if (json == null)
      {
        Log.Debug("MusicInfoHandler: Wikipedia summary {0} failed: {1}", title, error);
        return null;
      }
      try
      {
        var root = ParseJsonObject(json);
        var data = new WikiData();
        data.Bio = GetText(root, "extract");
        string image = string.Empty;
        var original = GetObject(root, "originalimage");
        double width = GetNumber(original, "width");
        if (original != null && width > 0 && width <= MaxWikiImageWidth)
        {
          image = GetText(original, "source");
        }
        if (image.Length == 0)
        {
          image = GetText(GetObject(root, "thumbnail"), "source");
        }
        data.Image = image;
        return data;
      }
      catch (Exception ex)
      {
        Log.Debug("MusicInfoHandler: Wikipedia summary {0} not readable: {1}", title, ex.Message);
        return null;
      }
    }

    private static List<MusicBrainzAlbumMatch> GetReleaseGroups(string artistMbid)
    {
      var groups = new List<MusicBrainzAlbumMatch>();
      const int pageSize = 100;
      int total = 0;
      for (int page = 0; page < MaxReleaseGroupPages; page++)
      {
        string url = BaseUrl + "release-group?artist=" + Uri.EscapeDataString(artistMbid) +
                     "&limit=" + pageSize.ToString(CultureInfo.InvariantCulture) +
                     "&offset=" + (page * pageSize).ToString(CultureInfo.InvariantCulture) + "&fmt=json";
        string error;
        string json = HttpGet(url, out error);
        if (json == null)
        {
          Log.Debug("MusicInfoHandler: MusicBrainz release-group browse page {0} failed: {1}", page + 1, error);
          break;
        }
        int count;
        try
        {
          var root = ParseJsonObject(json);
          var items = GetObjects(root, "release-groups");
          count = items.Count;
          total = (int)GetNumber(root, "release-group-count");
          foreach (var item in items)
          {
            groups.Add(ParseAlbumMatch(item));
          }
        }
        catch (Exception ex)
        {
          Log.Debug("MusicInfoHandler: MusicBrainz release-group browse page {0} not readable: {1}", page + 1, ex.Message);
          break;
        }
        if (count < pageSize)
        {
          break;
        }
        if (total > 0 && (page + 1) * pageSize >= total)
        {
          break;
        }
        if (page == MaxReleaseGroupPages - 1 && (total <= 0 || (page + 1) * pageSize < total))
        {
          Log.Warn("MusicInfoHandler: MusicBrainz release groups for {0} capped at {1} pages ({2} entries, reported total {3}); discography may be incomplete",
                   artistMbid, MaxReleaseGroupPages, groups.Count, total);
        }
      }
      Log.Debug("MusicInfoHandler: MusicBrainz release groups for {0}: {1}", artistMbid, groups.Count);
      return groups;
    }

    private static void FillDiscography(ArtistInfo info, List<MusicBrainzAlbumMatch> groups)
    {
      var albums = new List<MusicBrainzAlbumMatch>();
      var compilations = new List<MusicBrainzAlbumMatch>();
      var singles = new List<MusicBrainzAlbumMatch>();
      var misc = new List<MusicBrainzAlbumMatch>();
      foreach (var group in groups)
      {
        if (group.SecondaryTypes.Contains("Compilation", StringComparer.OrdinalIgnoreCase))
        {
          compilations.Add(group);
        }
        else if (group.SecondaryTypes.Count > 0)
        {
          misc.Add(group);
        }
        else if (string.Equals(group.PrimaryType, "Album", StringComparison.OrdinalIgnoreCase))
        {
          albums.Add(group);
        }
        else if (string.Equals(group.PrimaryType, "Single", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(group.PrimaryType, "EP", StringComparison.OrdinalIgnoreCase))
        {
          singles.Add(group);
        }
        else
        {
          misc.Add(group);
        }
      }
      info.Albums = FormatDiscography(albums);
      info.Compilations = FormatDiscography(compilations);
      info.Singles = FormatDiscography(singles);
      info.Misc = FormatDiscography(misc);
    }

    private static string FormatDiscography(List<MusicBrainzAlbumMatch> groups)
    {
      groups.Sort(delegate(MusicBrainzAlbumMatch a, MusicBrainzAlbumMatch b)
      {
        int date = String.CompareOrdinal(a.FirstReleaseDate ?? string.Empty, b.FirstReleaseDate ?? string.Empty);
        if (date != 0)
        {
          return date;
        }
        return string.Compare(a.Title, b.Title, StringComparison.OrdinalIgnoreCase);
      });
      var lines = new List<string>();
      var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var group in groups)
      {
        string year = MusicBrainzAlbumMatch.FirstYearText(group.FirstReleaseDate);
        if (year.Length == 0)
        {
          year = "----";
        }
        string key = year + "|" + NormalizeName(group.Title);
        if (!seen.Add(key))
        {
          continue;
        }
        lines.Add(year + " - " + group.Title);
        if (lines.Count >= MaxListEntries)
        {
          break;
        }
      }
      return string.Join("\n", lines.ToArray());
    }

    #endregion

    #region Album info

    public static AlbumInfo GetAlbumInfo(string releaseGroupMbid)
    {
      if (string.IsNullOrEmpty(releaseGroupMbid))
      {
        return null;
      }

      var releases = BrowseReleases(releaseGroupMbid);
      if (releases.Count == 0)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz release browse for release group {0} returned nothing", releaseGroupMbid);
        return null;
      }

      // Prefer official releases, dated ones first (oldest first).
      var candidates = new List<Dictionary<string, object>>();
      foreach (var release in releases)
      {
        if (string.Equals(GetText(release, "status"), "Official", StringComparison.OrdinalIgnoreCase))
        {
          candidates.Add(release);
        }
      }
      if (candidates.Count == 0)
      {
        candidates.AddRange(releases);
      }
      candidates.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
      {
        string da = GetText(a, "date");
        string db = GetText(b, "date");
        if (da.Length == 0 && db.Length > 0)
        {
          return 1;
        }
        if (db.Length == 0 && da.Length > 0)
        {
          return -1;
        }
        return String.CompareOrdinal(da, db);
      });

      int tried = 0;
      foreach (var candidate in candidates)
      {
        if (tried >= 3)
        {
          break;
        }
        tried++;
        string releaseMbid = GetText(candidate, "id");
        if (releaseMbid.Length == 0)
        {
          continue;
        }
        var album = LookupRelease(releaseMbid);
        if (album != null && album.Tracks.Length > 0)
        {
          return album;
        }
      }
      Log.Debug("MusicInfoHandler: no usable release found for release group {0}", releaseGroupMbid);
      return null;
    }

    private static List<Dictionary<string, object>> BrowseReleases(string releaseGroupMbid)
    {
      var releases = new List<Dictionary<string, object>>();
      string url = BaseUrl + "release?release-group=" + Uri.EscapeDataString(releaseGroupMbid) + "&limit=100&fmt=json";
      string error;
      string json = HttpGet(url, out error);
      if (json == null)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz release browse for {0} failed: {1}", releaseGroupMbid, error);
        return releases;
      }
      try
      {
        var root = ParseJsonObject(json);
        var items = GetObjects(root, "releases");
        foreach (var item in items)
        {
          releases.Add(item);
        }
        int total = (int)GetNumber(root, "release-count");
        if (items.Count >= 100 && (total <= 0 || total > releases.Count))
        {
          Log.Warn("MusicInfoHandler: MusicBrainz release browse for {0} capped at first {1} releases (reported total {2}); later releases are not inspected",
                   releaseGroupMbid, releases.Count, total);
        }
      }
      catch (Exception ex)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz release browse response not readable: {0}", ex.Message);
      }
      return releases;
    }

    private static AlbumInfo LookupRelease(string releaseMbid)
    {
      string url = BaseUrl + "release/" + Uri.EscapeDataString(releaseMbid) +
                   "?inc=recordings+artist-credits+labels+genres+tags+release-groups&fmt=json";
      string error;
      string json = HttpGet(url, out error);
      if (json == null)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz release lookup {0} failed: {1}", releaseMbid, error);
        return null;
      }
      Dictionary<string, object> root;
      try
      {
        root = ParseJsonObject(json);
      }
      catch (Exception ex)
      {
        Log.Debug("MusicInfoHandler: MusicBrainz release lookup {0} not readable: {1}", releaseMbid, ex.Message);
        return null;
      }

      var album = new AlbumInfo();
      album.Album = GetText(root, "title");
      album.Artist = BuildArtistCredit(root);
      album.AlbumArtist = album.Artist;

      var releaseGroup = GetObject(root, "release-group");
      string date = GetText(releaseGroup, "first-release-date");
      if (date.Length == 0)
      {
        date = GetText(root, "date");
      }
      string year = MusicBrainzAlbumMatch.FirstYearText(date);
      int yearNumber;
      if (year.Length == 4 && int.TryParse(year, NumberStyles.Integer, CultureInfo.InvariantCulture, out yearNumber))
      {
        album.Year = yearNumber;
      }

      var genres = new List<string>();
      var genreCounts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
      AddGenreCounts(root, genreCounts);
      AddGenreCounts(releaseGroup, genreCounts);
      genres.AddRange(TopNames(genreCounts, 5));
      album.Genre = string.Join(", ", genres.ToArray());

      var tagCounts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
      AddGenreCounts(root, "tags", tagCounts);
      AddGenreCounts(releaseGroup, "tags", tagCounts);
      var styles = new List<string>();
      foreach (string name in TopNames(tagCounts, 25))
      {
        if (genres.Contains(name, StringComparer.OrdinalIgnoreCase) || name.Trim().Length == 0 || char.IsDigit(name.Trim()[0]))
        {
          continue;
        }
        styles.Add(name.Trim());
        if (styles.Count >= 10)
        {
          break;
        }
      }
      album.Styles = string.Join(", ", styles.ToArray());
      album.Tones = string.Empty;
      album.Review = string.Empty;
      album.Rating = 0;
      album.Asin = string.Empty;

      var cover = GetObject(root, "cover-art-archive");
      if (cover != null && GetBool(cover, "front"))
      {
        album.Image = "https://coverartarchive.org/release/" + releaseMbid + "/front-500";
      }
      else
      {
        album.Image = string.Empty;
      }

      album.Tracks = BuildTrackList(root);
      return album;
    }

    private static string BuildTrackList(Dictionary<string, object> release)
    {
      var sb = new StringBuilder();
      int sequence = 0;
      foreach (var media in GetObjects(release, "media"))
      {
        foreach (var track in GetObjects(media, "tracks"))
        {
          sequence++;
          string title = GetText(track, "title");
          if (title.Length == 0)
          {
            title = GetText(GetObject(track, "recording"), "title");
          }
          double lengthMs = GetNumber(track, "length");
          if (lengthMs <= 0)
          {
            lengthMs = GetNumber(GetObject(track, "recording"), "length");
          }
          int seconds = (int)Math.Round(lengthMs / 1000.0);
          string clean = title.Replace("@", " ").Replace("|", " ").Trim();
          sb.Append(sequence.ToString(CultureInfo.InvariantCulture)).Append("@").Append(clean).Append("@").Append(seconds.ToString(CultureInfo.InvariantCulture)).Append("|");
        }
      }
      return sb.ToString();
    }

    private static string BuildArtistCredit(Dictionary<string, object> release)
    {
      var names = new List<string>();
      var parts = release.ContainsKey("artist-credit") ? release["artist-credit"] as object[] : null;
      if (parts != null)
      {
        foreach (var part in parts)
        {
          var credit = part as Dictionary<string, object>;
          if (credit == null)
          {
            continue;
          }
          string name = GetText(credit, "name");
          if (name.Length == 0)
          {
            name = GetText(GetObject(credit, "artist"), "name");
          }
          if (name.Length > 0)
          {
            names.Add(name);
          }
        }
      }
      return string.Join(" / ", names.ToArray());
    }

    private static void AddGenreCounts(Dictionary<string, object> root, Dictionary<string, double> counts)
    {
      AddGenreCounts(root, "genres", counts);
    }

    private static void AddGenreCounts(Dictionary<string, object> root, string key, Dictionary<string, double> counts)
    {
      if (root == null)
      {
        return;
      }
      foreach (var item in GetObjects(root, key))
      {
        string name = GetText(item, "name").Trim();
        if (name.Length == 0)
        {
          continue;
        }
        double count = GetNumber(item, "count");
        double existing;
        if (!counts.TryGetValue(name, out existing) || count > existing)
        {
          counts[name] = count;
        }
      }
    }

    private static List<string> GetTopNames(Dictionary<string, object> root, string key, int max)
    {
      var counts = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
      AddGenreCounts(root, key, counts);
      return TopNames(counts, max);
    }

    private static List<string> TopNames(Dictionary<string, double> counts, int max)
    {
      var pairs = new List<KeyValuePair<string, double>>(counts);
      pairs.Sort(delegate(KeyValuePair<string, double> a, KeyValuePair<string, double> b)
      {
        int c = b.Value.CompareTo(a.Value);
        if (c != 0)
        {
          return c;
        }
        return string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase);
      });
      var result = new List<string>();
      foreach (var pair in pairs)
      {
        result.Add(pair.Key);
        if (result.Count >= max)
        {
          break;
        }
      }
      return result;
    }

    #endregion

    #region JSON helpers

    private static MusicBrainzArtistMatch ParseArtistMatch(Dictionary<string, object> item)
    {
      var match = new MusicBrainzArtistMatch();
      match.Id = GetText(item, "id");
      match.Name = GetText(item, "name");
      match.SortName = GetText(item, "sort-name");
      match.Type = GetText(item, "type");
      match.Country = GetText(item, "country");
      match.Disambiguation = GetText(item, "disambiguation");
      string area = GetNestedName(item, "area");
      match.Area = area;
      match.Score = GetNumber(item, "score");
      return match;
    }

    private static MusicBrainzAlbumMatch ParseAlbumMatch(Dictionary<string, object> item)
    {
      var match = new MusicBrainzAlbumMatch();
      match.Id = GetText(item, "id");
      match.Title = GetText(item, "title");
      match.PrimaryType = GetText(item, "primary-type");
      match.FirstReleaseDate = GetText(item, "first-release-date");
      if (match.FirstReleaseDate.Length == 0)
      {
        match.FirstReleaseDate = GetText(item, "firstReleaseDate");
      }
      match.Score = GetNumber(item, "score");
      var secondary = item.ContainsKey("secondary-types") ? item["secondary-types"] as object[] : null;
      if (secondary != null)
      {
        foreach (var entry in secondary)
        {
          if (entry != null)
          {
            string text = Convert.ToString(entry, CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(text))
            {
              match.SecondaryTypes.Add(text);
            }
          }
        }
      }
      return match;
    }

    private static Dictionary<string, object> ParseJsonObject(string json)
    {
      var serializer = new JavaScriptSerializer();
      serializer.MaxJsonLength = 32 * 1024 * 1024;
      return serializer.DeserializeObject(json) as Dictionary<string, object>;
    }

    private static object GetValue(Dictionary<string, object> obj, string key)
    {
      if (obj == null || key == null || !obj.ContainsKey(key))
      {
        return null;
      }
      return obj[key];
    }

    private static Dictionary<string, object> GetObject(Dictionary<string, object> obj, string key)
    {
      return GetValue(obj, key) as Dictionary<string, object>;
    }

    private static List<Dictionary<string, object>> GetObjects(Dictionary<string, object> obj, string key)
    {
      var result = new List<Dictionary<string, object>>();
      var array = GetValue(obj, key) as object[];
      if (array != null)
      {
        foreach (var entry in array)
        {
          var dictionary = entry as Dictionary<string, object>;
          if (dictionary != null)
          {
            result.Add(dictionary);
          }
        }
      }
      return result;
    }

    private static string GetText(Dictionary<string, object> obj, string key)
    {
      object value = GetValue(obj, key);
      if (value == null)
      {
        return string.Empty;
      }
      if (value is string)
      {
        return (string)value;
      }
      if (value is DateTime)
      {
        return ((DateTime)value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
      }
      if (value is object[])
      {
        var parts = new List<string>();
        foreach (var entry in (object[])value)
        {
          if (entry != null)
          {
            string text = Convert.ToString(entry, CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(text))
            {
              parts.Add(text);
            }
          }
        }
        return string.Join(", ", parts.ToArray());
      }
      return Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static string GetNestedName(Dictionary<string, object> obj, string key)
    {
      return GetText(GetObject(obj, key), "name");
    }

    private static double GetNumber(Dictionary<string, object> obj, string key)
    {
      object value = GetValue(obj, key);
      if (value == null)
      {
        return 0;
      }
      if (value is double)
      {
        return (double)value;
      }
      if (value is int)
      {
        return (int)value;
      }
      if (value is long)
      {
        return (long)value;
      }
      if (value is decimal)
      {
        return (double)(decimal)value;
      }
      double parsed;
      if (double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
      {
        return parsed;
      }
      return 0;
    }

    private static bool GetBool(Dictionary<string, object> obj, string key)
    {
      object value = GetValue(obj, key);
      if (value == null)
      {
        return false;
      }
      if (value is bool)
      {
        return (bool)value;
      }
      string text = Convert.ToString(value, CultureInfo.InvariantCulture);
      return string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(text, "yes", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(text, "1", StringComparison.Ordinal);
    }

    #endregion

    #region Text helpers

    private static List<string> GetArtistSearchVariants(string name)
    {
      var list = new List<string>();
      list.Add(name);
      int comma = name.LastIndexOf(',');
      if (comma > 0 && comma < name.Length - 1)
      {
        string prefix = name.Substring(comma + 1).Trim();
        string rest = name.Substring(0, comma).Trim();
        if (prefix.Length > 0 && rest.Length > 0)
        {
          list.Add(prefix + " " + rest);
        }
      }
      else if (name.StartsWith("The ", StringComparison.OrdinalIgnoreCase) && name.Length > 4)
      {
        list.Add(name.Substring(4).Trim() + ", The");
      }
      return list;
    }

    /// <summary>
    /// Escapes Lucene special characters so artist and release-group phrases are matched literally.
    /// </summary>
    private static string EscapePhrase(string value)
    {
      if (string.IsNullOrEmpty(value))
      {
        return string.Empty;
      }
      const string special = "\\\"+-/:*?~!^()[]{}";
      var sb = new StringBuilder(value.Length);
      foreach (char c in value)
      {
        if (special.IndexOf(c) >= 0)
        {
          sb.Append('\\');
        }
        sb.Append(c);
      }
      return sb.ToString();
    }

    /// <summary>
    /// Lowercase, accent-folded, punctuation-free form used for exact matching.
    /// </summary>
    public static string NormalizeName(string value)
    {
      if (string.IsNullOrEmpty(value))
      {
        return string.Empty;
      }
      string decomposed = value.Normalize(NormalizationForm.FormD);
      var sb = new StringBuilder();
      bool lastSpace = true;
      foreach (char c in decomposed)
      {
        if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
        {
          continue;
        }
        char lower = char.ToLowerInvariant(c);
        if (char.IsLetterOrDigit(lower))
        {
          sb.Append(lower);
          lastSpace = false;
        }
        else if (!lastSpace)
        {
          sb.Append(' ');
          lastSpace = true;
        }
      }
      string result = sb.ToString().Trim();
      if (result.StartsWith("the ", StringComparison.Ordinal))
      {
        result = result.Substring(4).Trim();
      }
      return result;
    }

    #endregion

    #region HTTP

    private static string HttpGet(string url, out string error)
    {
      error = string.Empty;
      WebLookup lookup = CurrentLookup;
      DateTime startedUtc = DateTime.UtcNow;
      for (int attempt = 1; attempt <= MaxRequestAttempts; attempt++)
      {
        if (lookup != null && lookup.StopRequested)
        {
          error = "Stopped";
          return null;
        }
        lock (RateLimitLock)
        {
          int wait = MinRequestIntervalMs - (int)(DateTime.UtcNow - _lastRequestUtc).TotalMilliseconds;
          while (wait > 0 && (lookup == null || !lookup.StopRequested))
          {
            int step = Math.Min(100, wait);
            Thread.Sleep(step);
            wait -= step;
          }
          if (lookup != null && lookup.StopRequested)
          {
            error = "Stopped";
            return null;
          }
          _lastRequestUtc = DateTime.UtcNow;
        }
        HttpWebRequest request = null;
        try
        {
          request = (HttpWebRequest)WebRequest.Create(url);
          request.UserAgent = UserAgent;
          request.Accept = "application/json";
          request.Timeout = RequestTimeoutMs;
          request.ReadWriteTimeout = RequestTimeoutMs;
          request.KeepAlive = false;
          request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
          if (lookup != null)
          {
            lookup.RegisterRequest(request);
          }
          using (var response = (HttpWebResponse)request.GetResponse())
          using (var stream = response.GetResponseStream())
          using (var reader = new StreamReader(stream, Encoding.UTF8))
          {
            return reader.ReadToEnd();
          }
        }
        catch (WebException ex)
        {
          if (lookup != null && lookup.StopRequested)
          {
            error = "Stopped";
            break;
          }
          var response = ex.Response as HttpWebResponse;
          int status = response == null ? 0 : (int)response.StatusCode;
          int retryAfterSeconds = 0;
          if (response != null)
          {
            string retryAfter = response.Headers["Retry-After"];
            int.TryParse(retryAfter, NumberStyles.Integer, CultureInfo.InvariantCulture, out retryAfterSeconds);
            response.Close();
          }
          error = status > 0 ? "HTTP " + status.ToString(CultureInfo.InvariantCulture) : ex.Status.ToString();
          bool retryable = status == 0 || status == 408 || status == 429 || status == 500 || status == 503 || status == 504;
          Log.Debug("MusicInfoHandler: MusicBrainz request attempt {0}/{1} failed ({2})", attempt, MaxRequestAttempts, error);
          int elapsedMs = (int)(DateTime.UtcNow - startedUtc).TotalMilliseconds;
          if (!retryable || attempt == MaxRequestAttempts || elapsedMs >= RetryBudgetMs)
          {
            break;
          }
          // MusicBrainz answers busy search requests with 503 and Retry-After: 1 while it sheds load.
          int backoff = retryAfterSeconds > 0 ? retryAfterSeconds * 1000 + 250 : attempt * 1000 + 250;
          if (backoff > 5000)
          {
            backoff = 5000;
          }
          while (backoff > 0 && (lookup == null || !lookup.StopRequested))
          {
            int step = Math.Min(100, backoff);
            Thread.Sleep(step);
            backoff -= step;
          }
          if (lookup != null && lookup.StopRequested)
          {
            error = "Stopped";
            break;
          }
        }
        catch (Exception ex)
        {
          if (lookup != null && lookup.StopRequested)
          {
            error = "Stopped";
            break;
          }
          error = ex.Message;
          Log.Debug("MusicInfoHandler: MusicBrainz request failed: {0}", error);
          break;
        }
        finally
        {
          if (request != null && lookup != null)
          {
            lookup.UnregisterRequest(request);
          }
        }
      }
      return null;
    }

    #endregion
  }
}
