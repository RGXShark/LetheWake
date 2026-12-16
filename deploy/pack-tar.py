"""Set POSIX launch permissions even when packing on Windows."""
import pathlib
import sys
import tarfile

def metadata(entry):
    entry.mode = 0o755 if entry.isdir() or pathlib.PurePosixPath(entry.name).name in {
        "lethewake.sh", "lethewake", "lethewake-web", "lethewake-watchdog"
    } else 0o644
    return entry

root = pathlib.Path(sys.argv[1])
with tarfile.open(str(root) + ".tar.gz", "w:gz", compresslevel=5) as archive:
    archive.add(root, arcname=root.name, filter=metadata)
