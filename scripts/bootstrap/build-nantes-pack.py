"""Package the native Nantes Bootstrap profile for distribution."""

import argparse
import io
import json
from pathlib import Path
from zipfile import ZIP_STORED, ZipFile, ZipInfo


ROOT = Path(__file__).resolve().parents[2] / "deploy" / "bootstrap"
SOURCE = ROOT / "profiles" / "rss-2-0-complete"
PACK = ROOT / "packs" / "nantes"
ARCHIVE = PACK / "nantes.pack.zip"


def build() -> bytes:
    manifest = json.loads((PACK / "pack.json").read_text(encoding="utf-8"))
    profile, = manifest["definition"]["profiles"]
    native = json.loads((SOURCE / "profile.yaml").read_text(encoding="utf-8"))
    files = {"pack.json": (PACK / "pack.json").read_bytes()}
    archive_paths = {}
    for path in profile["resources"]:
        resource = Path(path)
        prefix = "" if resource.parent.name == "common" else f"{resource.parent.name}-"
        name = f"{prefix}{resource.stem}.yaml"
        archive_paths[name] = path
        files[path] = (SOURCE / name).read_bytes()
    declarations = {path.name for path in SOURCE.glob("*.yaml")} - {"profile.yaml"}
    if declarations != archive_paths.keys():
        raise ValueError("Every native Nantes resource must have exactly one Pack path.")
    infrastructure = native["definition"]["infrastructure"]
    for variant in infrastructure["variants"]:
        variant["resourceFiles"] = [archive_paths[name] for name in variant["resourceFiles"]]
    descriptor = {
        "apiVersion": native["apiVersion"],
        "kind": native["kind"],
        "metadata": {"namespace": profile["namespace"], "name": profile["name"], "tags": {}, "annotations": {}},
        "definition": {
            "version": profile["version"],
            "displayName": manifest["metadata"]["displayName"],
            "targetScope": native["definition"]["targetScope"],
            "infrastructure": infrastructure,
            "bindings": native["definition"]["bindings"],
        },
    }
    files[profile["path"]] = (json.dumps(descriptor, indent=2, ensure_ascii=False) + "\n").encode("utf-8")
    output = io.BytesIO()
    with ZipFile(output, "w", compression=ZIP_STORED) as archive:
        for name, contents in sorted(files.items()):
            entry = ZipInfo(name, date_time=(2000, 1, 1, 0, 0, 0))
            entry.create_system = 3
            archive.writestr(entry, contents)
    return output.getvalue()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Verify the shipped archive matches its sources.")
    args = parser.parse_args()
    archive = build()
    if args.check:
        if not ARCHIVE.is_file() or ARCHIVE.read_bytes() != archive:
            parser.exit(1, "The Nantes Pack differs from its native profile. Rebuild it with this script.\n")
    else:
        ARCHIVE.write_bytes(archive)


if __name__ == "__main__":
    main()
