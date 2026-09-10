#!/usr/bin/env python3
"""Extract a .zip / .tar.gz / .tar.xz archive into a directory.

Used by the top level makefile instead of calling tar(1) directly: GNU tar on
Windows reads a leading "C:/" as host:path, and renaming a freshly extracted
tree often trips over virus scanners still holding handles open. Extracting
straight into the destination avoids both problems and behaves identically on
Windows, Linux and macOS.

    unpack.py <archive> <destdir> [--strip N]

The destination is removed first, so the operation is idempotent.
"""

import argparse
import os
import posixpath
import shutil
import stat
import sys
import tarfile
import zipfile


def _strip(name, count):
    """Drop the leading `count` path components, or None if nothing is left."""
    parts = [p for p in name.replace(os.sep, "/").split("/") if p not in ("", ".")]
    if len(parts) <= count:
        return None
    rest = parts[count:]
    if any(p == ".." for p in rest):
        raise ValueError("refusing to extract path escaping the destination: %s" % name)
    return posixpath.join(*rest)


def _extract_zip(archive, dest, strip):
    with zipfile.ZipFile(archive) as zf:
        for info in zf.infolist():
            rel = _strip(info.filename, strip)
            if rel is None:
                continue
            target = os.path.join(dest, rel)
            if info.is_dir():
                os.makedirs(target, exist_ok=True)
                continue
            os.makedirs(os.path.dirname(target), exist_ok=True)
            with zf.open(info) as src, open(target, "wb") as dst:
                shutil.copyfileobj(src, dst)
            # Zip stores unix permissions in the top 16 bits of external_attr.
            mode = info.external_attr >> 16
            if mode & stat.S_IXUSR:
                os.chmod(target, os.stat(target).st_mode | 0o111)


def _extract_tar(archive, dest, strip):
    with tarfile.open(archive) as tf:
        for member in tf.getmembers():
            rel = _strip(member.name, strip)
            if rel is None:
                continue
            member.name = rel
            tf.extract(member, dest)


def main(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive")
    parser.add_argument("dest")
    parser.add_argument("--strip", type=int, default=0,
                        help="number of leading path components to remove")
    args = parser.parse_args(argv)

    if not os.path.isfile(args.archive):
        sys.exit("unpack: no such archive: %s" % args.archive)

    if os.path.exists(args.dest):
        shutil.rmtree(args.dest)
    os.makedirs(args.dest, exist_ok=True)

    if zipfile.is_zipfile(args.archive):
        _extract_zip(args.archive, args.dest, args.strip)
    elif tarfile.is_tarfile(args.archive):
        _extract_tar(args.archive, args.dest, args.strip)
    else:
        sys.exit("unpack: unrecognised archive format: %s" % args.archive)


if __name__ == "__main__":
    main(sys.argv[1:])
