"""Build the shipped Nantes archive from its versioned Pack manifests."""

import argparse
import io
import json
from pathlib import Path
from zipfile import ZIP_STORED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[2] / "deploy" / "bootstrap"
SOURCE = ROOT / "packs" / "nantes"
ARCHIVE = ROOT / "profiles" / "rss-2-0-complete" / "nantes.pack.zip"


def build() -> bytes:
    manifest = json.loads((SOURCE / "pack.json").read_text(encoding="utf-8"))
    profile, = manifest["definition"]["profiles"]
    files = sorted({"pack.json", profile["path"], *profile["resources"]})
    output = io.BytesIO()
    with ZipFile(output, "w", compression=ZIP_STORED) as archive:
        for name in files:
            entry = ZipInfo(name, date_time=(2000, 1, 1, 0, 0, 0))
            entry.create_system = 3
            manifest = (SOURCE / name).read_text(encoding="utf-8")
            archive.writestr(entry, manifest.encode("utf-8"))
    return output.getvalue()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Verify the shipped archive matches its sources.")
    args = parser.parse_args()
    archive = build()
    if args.check:
        if not ARCHIVE.is_file() or ARCHIVE.read_bytes() != archive:
            parser.exit(1, "The bundled Nantes archive differs from its sources. Rebuild it with this script.\n")
    else:
        ARCHIVE.write_bytes(archive)


if __name__ == "__main__":
    main()
