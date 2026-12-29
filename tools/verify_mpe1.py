#!/usr/bin/env python3
"""Structural, packaging and payload verification of an MPE1 package."""

import argparse
import hashlib
import pathlib
import struct
import sys
import xml.etree.ElementTree as ET
import zipfile


def check_anycpu_dll(data):
    if data[:2] != b"MZ":
        return "not a PE image"
    pe_offset = struct.unpack_from("<I", data, 0x3C)[0]
    if data[pe_offset:pe_offset + 4] != b"PE\0\0":
        return "missing PE signature"
    machine = struct.unpack_from("<H", data, pe_offset + 4)[0]
    if machine != 0x014C:
        return "unexpected COFF machine 0x%04x" % machine
    magic = struct.unpack_from("<H", data, pe_offset + 24)[0]
    if magic != 0x10B:
        return "expected PE32 (AnyCPU), got magic 0x%04x" % magic
    # Optional header data directories start at +96 for PE32; CLR header is index 14.
    clr_dir = pe_offset + 24 + 96 + 14 * 8
    clr_rva, clr_size = struct.unpack_from("<II", data, clr_dir)
    if clr_rva == 0 or clr_size == 0:
        return "missing CLR header"
    sections = struct.unpack_from("<H", data, pe_offset + 6)[0]
    opt_size = struct.unpack_from("<H", data, pe_offset + 20)[0]
    sec_table = pe_offset + 24 + opt_size
    file_offset = 0
    for index in range(sections):
        entry = sec_table + index * 40
        virtual_size, virtual_address, raw_size, raw_ptr = struct.unpack_from("<IIII", data, entry + 8)
        if virtual_address <= clr_rva < virtual_address + max(virtual_size, raw_size):
            file_offset = raw_ptr + (clr_rva - virtual_address)
            break
    if file_offset == 0 or file_offset + 72 > len(data):
        return "CLR header outside image"
    cor_flags = struct.unpack_from("<I", data, file_offset + 16)[0]
    if not (cor_flags & 0x0001):
        return "CLR ILONLY flag missing"
    if cor_flags & 0x0002:
        return "CLR 32BITREQUIRED flag set (not AnyCPU)"
    return None


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("package")
    args = parser.parse_args()
    package = pathlib.Path(args.package)
    errors = []

    sidecar = package.with_suffix(".mpe1.sha256")
    if sidecar.is_file():
        expected = sidecar.read_text(encoding="utf-8").split()[0].lower()
        actual = hashlib.sha256(package.read_bytes()).hexdigest()
        if expected != actual:
            errors.append("sha256 sidecar mismatch")
    else:
        errors.append("missing sha256 sidecar %s" % sidecar.name)

    with zipfile.ZipFile(package) as archive:
        names = set(archive.namelist())
        if "MediaPortalExtension.xml" not in names:
            print("missing MediaPortalExtension.xml")
            return 1
        root = ET.fromstring(archive.read("MediaPortalExtension.xml"))
        platform = root.findtext(".//PlatformCompatibility")
        if platform != "AnyCPU":
            errors.append("PlatformCompatibility is %r, expected AnyCPU" % platform)
        if root.findtext("IsSkin") != "false":
            errors.append("IsSkin must be false")
        dependency = root.find(".//Dependencies/Items/DependencyItem")
        if dependency is None or dependency.findtext("Type") != "MediaPortal":
            errors.append("missing MediaPortal dependency")
        else:
            major = dependency.findtext("./MinVersion/Major")
            minor = dependency.findtext("./MinVersion/Minor")
            if (major, minor) != ("1", "39"):
                errors.append("unexpected minimum version %s.%s" % (major, minor))
        sections_xml = root.find("Sections")
        if sections_xml is None or "InstallFiles" not in ET.tostring(sections_xml, encoding="unicode"):
            errors.append("missing InstallFiles wizard section")
        groups = root.findall(".//Groups/Items/GroupItem/Files/Items/FileItem")
        unique = root.findall(".//UniqueFileList/Items/FileItem")
        if not groups:
            errors.append("no file items")
        if len(groups) != len(unique):
            errors.append("UniqueFileList has %d items, group has %d" % (len(unique), len(groups)))
        version_parts = [root.findtext(".//GeneralInfo/Version/" + tag)
                         for tag in ("Major", "Minor", "Build", "Revision")]
        if not all(part is not None for part in version_parts):
            errors.append("incomplete GeneralInfo/Version")
        else:
            expected_name = "MusicInfoHandler-%s.mpe1" % ".".join(version_parts)
            if package.name != expected_name:
                errors.append("package filename %r does not match version %s" % (package.name, expected_name))
        dll_count = 0
        for item in groups:
            zip_name = item.findtext("ZipFileName")
            destination = item.findtext("DestinationFilename")
            if not zip_name or not destination:
                errors.append("incomplete file item")
                continue
            if "%Skin%" in destination:
                errors.append("unexpected %%Skin%% destination %s" % destination)
            if "WindowPlugins.dll" in zip_name:
                errors.append("obsolete WindowPlugins.dll in payload")
            member = zip_name.replace("\\", "/")
            if member not in names:
                errors.append("missing payload %s" % zip_name)
                continue
            data = archive.read(member)
            if member.lower().endswith(".dll"):
                dll_count += 1
                problem = check_anycpu_dll(data)
                if problem:
                    errors.append("payload %s: %s" % (zip_name, problem))
        if dll_count != 2:
            errors.append("expected 2 payload DLLs, found %d" % dll_count)

        print("package:", package.name)
        print("version:", ".".join(part or "?" for part in version_parts))
        print("files:", len(groups), "unique:", len(unique), "DLLs:", dll_count)
        print("platform:", platform)
        print("payload entries:", len(names) - 1)
        if errors:
            for error in errors:
                print("ERROR:", error)
            return 1
        print("OK")
        return 0


if __name__ == "__main__":
    sys.exit(main())
