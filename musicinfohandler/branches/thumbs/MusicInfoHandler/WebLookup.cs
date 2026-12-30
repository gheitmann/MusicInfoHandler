using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using MediaPortal.GUI.Library;
using MediaPortal.Music.Database;
using MediaPortal.Profile;
using SQLite.NET;

namespace MusicInfoHandler
{
  class WebLookup
  {

    #region variables

    private const int ThreadJoinTimeoutMs = 5000;

    private readonly SQLiteResultSet _artistResults;
    private readonly SQLiteResultSet _albumResults;
    private static bool _strippedPrefixes;
    private static string _artistPrefixes;
    private static WebLookup _activeLookup;
    private readonly object _requestsLock = new object();
    private readonly List<HttpWebRequest> _activeRequests = new List<HttpWebRequest>();
    private Thread _threadAlbum;
    private Thread _threadArtist;

    /// <summary>Per-instance stop flag; stopping the process plugin never blocks GUI lookups.</summary>
    public volatile bool StopRequested;

    /// <summary>Stops the active background lookup instance and waits for its workers.</summary>
    public static void Stop()
    {
      WebLookup active = Interlocked.Exchange(ref _activeLookup, null);
      if (active == null)
      {
        return;
      }
      active.StopRequested = true;
      active.AbortActiveRequests();
      active.JoinThreads();
    }

    internal void RegisterRequest(HttpWebRequest request)
    {
      lock (_requestsLock)
      {
        if (StopRequested)
        {
          request.Abort();
        }
        else
        {
          _activeRequests.Add(request);
        }
      }
    }

    internal void UnregisterRequest(HttpWebRequest request)
    {
      lock (_requestsLock)
      {
        _activeRequests.Remove(request);
      }
    }

    private void AbortActiveRequests()
    {
      lock (_requestsLock)
      {
        foreach (HttpWebRequest request in _activeRequests)
        {
          try
          {
            request.Abort();
          }
          catch (Exception ex)
          {
            Log.Debug("MusicInfoHandler: failed to abort request: {0}", ex.Message);
          }
        }
      }
    }

    private static void JoinThread(Thread thread)
    {
      if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
      {
        try
        {
          thread.Join(ThreadJoinTimeoutMs);
        }
        catch (ThreadStateException)
        {
        }
      }
    }

    private void JoinThreads()
    {
      JoinThread(_threadAlbum);
      JoinThread(_threadArtist);
    }

    private void SleepIfRunning(int milliseconds)
    {
      while (milliseconds > 0 && !StopRequested)
      {
        int step = Math.Min(100, milliseconds);
        Thread.Sleep(step);
        milliseconds -= step;
      }
    }

    private const string StrArtistSQL = "select strArtist from artist where lower(strArtist) not in (select lower(strArtist) from artistinfo)";
    private const string StrAlbumSQL = "select rtrim(t.strAlbum), rtrim(ltrim(t.strAlbumArtist, '| '), ' |') from tracks t " +
                               "where not exists (select 1 from albumInfo a where lower(rtrim(a.strAlbum)) = lower(rtrim(t.strAlbum)) " +
                               "and lower(rtrim(a.strArtist)) = lower(rtrim(ltrim(t.strAlbumArtist, '| '), ' |'))) " +
                               "group by lower(rtrim(t.strAlbum)), lower(rtrim(ltrim(t.strAlbumArtist, '| '), ' |')) order by 2,1";

    #endregion

    #region ctor

    /// <summary>
    /// CTOR but will also kick off separate threads to scrape artist and album info
    /// </summary>
    public WebLookup()
    {

      using (Settings xmlreader = new MPSettings())
      {
        _strippedPrefixes = xmlreader.GetValueAsBool("musicfiles", "stripartistprefixes", false);
        _artistPrefixes = xmlreader.GetValueAsString("musicfiles", "artistprefixes", "The, Les, Die");
      }

      _albumResults = MusicDatabase.DirectExecute(StrAlbumSQL);
      if (_albumResults.Rows.Count == 0)
      {
        Log.Info("MusicInfoHandler: No albums Found in Database");
      }
      else
      {
        _activeLookup = this;
        _threadAlbum = new Thread(ProcessAlbums) {Name = "MusicInfoHandler: Album"};
        _threadAlbum.Start();
      }

      _artistResults = MusicDatabase.DirectExecute(StrArtistSQL);
      if (_artistResults.Rows.Count == 0)
      {
        Log.Info("MusicInfoHandler: No artists Found in Database");
      }
      else
      {
        _activeLookup = this;
        _threadArtist = new Thread(ProcessArtists) {Name = "MusicInfoHandler: Artist"};
        _threadArtist.Start();
      }
    }

    #endregion

    #region handle lookups

    /// <summary>
    /// taken from audioscrobbler plugin code to reverse where prefix has been swapped
    /// eg. The Beatles => Beatles, The or Die Toten Hosen => Toten Hosen ,Die
    /// and will change back to the artist name
    /// </summary>
    /// <param name="aStrippedArtist">Value stored in database with prefix at the end</param>
    /// <returns>What should be actual string in tag</returns>
    private static string UndoArtistPrefix(string aStrippedArtist)
    {
      try
      {
        string[] allPrefixes = null;
        allPrefixes = _artistPrefixes.Split(',');
        if (allPrefixes.Length > 0)
        {
          for (int i = 0; i < allPrefixes.Length; i++)
          {
            string cpyPrefix = allPrefixes[i];
            if (!aStrippedArtist.ToLowerInvariant().EndsWith(cpyPrefix.ToLowerInvariant())) continue;
            // strip the separating "," as well
            int prefixPos = aStrippedArtist.IndexOf(',');
            if (prefixPos <= 0) continue;
            aStrippedArtist = aStrippedArtist.Remove(prefixPos);
            cpyPrefix = cpyPrefix.Trim(new char[] { ' ', ',' });
            aStrippedArtist = cpyPrefix + " " + aStrippedArtist;
            // abort here since artists should only have one prefix stripped
            return aStrippedArtist;
          }
        }
      }
      catch (Exception ex)
      {
        Log.Error("AudioscrobblerBase: An error occured undoing prefix strip for artist: {0} - {1}", aStrippedArtist,
                  ex.Message);
      }

      return aStrippedArtist;
    }

    /// <summary>
    /// This is the artist thread.
    /// Loops over all artists which do not already have artist info and attempts to get it from MusicBrainz
    /// </summary>
    private void ProcessArtists()
    {
      MusicBrainzGrabber.CurrentLookup = this;
      foreach (var strArtist in _artistResults.Rows.Select(row => row.fields[0]).Where(strArtist => !string.IsNullOrEmpty(strArtist.Trim())).Where(strArtist => strArtist.ToLower() != "unknown" && strArtist.ToLower() != "various" && strArtist.ToLower() != "various artists"))
      {
        if (StopRequested)
        {
          break;
        }
        try
        {

          var strCleanArtist = strArtist;
          Log.Debug("Processing Artist: {0}", strArtist);
          if (_strippedPrefixes)
          {
            strCleanArtist = UndoArtistPrefix(strArtist);
          }

          bool ambiguous;
          var artistMatch = MusicBrainzGrabber.ResolveArtist(strCleanArtist, out ambiguous);
          if (artistMatch == null)
          {
            Log.Debug("MusicInfoHandler: no unique MusicBrainz artist for '{0}'{1}", strCleanArtist, ambiguous ? " (ambiguous)" : string.Empty);
            SleepIfRunning(250);
            continue;
          }

          var ai = MusicBrainzGrabber.GetArtistInfo(artistMatch.Id);
          if (ai != null)
          {
            // because we are cleansing artist name during search it might no longer reflect the original
            // one tagged against tracks.   Reset this
            ai.Artist = strArtist;
            MusicDatabase.Instance.AddArtistInfo(ai);
            Log.Debug("Added ArtistInfo for: {0} (MusicBrainz {1})", strArtist, artistMatch.Id);
          }
          SleepIfRunning(250);

        }
        catch (Exception ex)
        {
          Log.Error("MusicInfoHandler: artist lookup failed for '{0}': {1}", strArtist, ex.Message);
        }
      }
      MusicBrainzGrabber.CurrentLookup = null;
      Log.Info("MusicInfoHandler: artist lookups complete");
    }

    /// <summary>
    /// This is the album thread.
    /// Loops over all albums which do not already have album info and attempts to get it from MusicBrainz
    /// </summary>
    private void ProcessAlbums()
    {
      MusicBrainzGrabber.CurrentLookup = this;
      foreach (var row in _albumResults.Rows)
      {
        if (StopRequested)
        {
          break;
        }
        try
        {

          var strAlbum = row.fields[0].Trim();
          var strAlbumArtist = row.fields[1].Trim();
          var strCleanAlbumArtist = strAlbumArtist;

          if (String.IsNullOrEmpty(strAlbum) || string.IsNullOrEmpty(strAlbumArtist))
          {
            continue;
          }
          if (strAlbum.ToLower() == "unknown" || strAlbumArtist.ToLower() == "unknown" ||
              strAlbumArtist.ToLower() == "various" || strAlbumArtist.ToLower() == "various artists")
          {
            continue;
          }

          if (_strippedPrefixes)
          {
            strCleanAlbumArtist = UndoArtistPrefix(strAlbumArtist);
          }

          Log.Debug("Processing Album: {0} - {1}", strAlbumArtist, strAlbum);

          bool ambiguous;
          var artistMatch = MusicBrainzGrabber.ResolveArtist(strCleanAlbumArtist, out ambiguous);
          if (artistMatch == null)
          {
            Log.Debug("MusicInfoHandler: no unique MusicBrainz artist for album artist '{0}'{1}", strCleanAlbumArtist, ambiguous ? " (ambiguous)" : string.Empty);
            SleepIfRunning(250);
            continue;
          }

          var albums = MusicBrainzGrabber.SearchAlbums(artistMatch.Id, strAlbum);
          var exactAlbums = MusicBrainzGrabber.FilterExactAlbums(strAlbum, albums);
          MusicBrainzAlbumMatch albumMatch = null;
          if (exactAlbums.Count > 0)
          {
            albumMatch = exactAlbums[0];
          }
          else if (albums.Count == 1)
          {
            albumMatch = albums[0];
          }
          if (albumMatch == null)
          {
            Log.Debug("MusicInfoHandler: no unique MusicBrainz album for '{0} - {1}'", strAlbumArtist, strAlbum);
            SleepIfRunning(250);
            continue;
          }

          var ai = MusicBrainzGrabber.GetAlbumInfo(albumMatch.Id);
          if (ai != null)
          {
            // because we are cleansing artist name during search it might no longer reflect the original
            // one tagged against tracks.   Reset this
            ai.Artist = strAlbumArtist;
            ai.AlbumArtist = strAlbumArtist;
            ai.Album = strAlbum;
            MusicDatabase.Instance.AddAlbumInfo(ai);
            Log.Debug("Added AlbumInfo for: {0} - {1} (MusicBrainz {2})", strAlbum, strAlbumArtist, albumMatch.Id);
          }
          SleepIfRunning(250);

        }
        catch (Exception ex)
        {
          Log.Error("MusicInfoHandler: album lookup failed for row '{0}': {1}", string.Join(" - ", row.fields), ex.Message);
        }
      }
      MusicBrainzGrabber.CurrentLookup = null;
      Log.Info("MusicInfoHandler: album lookups complete");
    }

    #endregion

  }
}
