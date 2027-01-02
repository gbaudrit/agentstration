import copy
import unittest
import images
import smoke

class Crawl4AIImageContracts(unittest.TestCase):
    def test_real_identity_and_version_drive_generic_smoke(self):
        entry = images.catalogue("crawl4ai")
        self.assertEqual("Agentstration.Extensions.Crawl4AI", entry["extensionId"])
        self.assertEqual("0.1.0", entry["version"])
        delivery = {"extension": entry}
        manifest = {"protocolVersion": entry["aepVersion"], "extension": {"id": entry["extensionId"], "version": entry["version"]}, "contributions": {"tools": [{"id": "crawl4ai.web.fetch"}]}}
        manifest["capabilities"] = {"aep.declarative-catalogue": {"version": "1.0", "endpoint": "/aep/declarative-catalogue"},
                                    "aep.declarative-catalogue.data-source-profiles": {"version": "1.0"}}
        for kind, ids in entry.get("contributions", {}).items():
            manifest["contributions"][kind] = [{"id": value} for value in ids]
        smoke.check_manifest(manifest, delivery)
        smoke.check_declarative_catalogue({"extensionId": "Agentstration.Extensions.Crawl4AI", "extensionVersion": "0.1.0",
            "catalogues": [{"namespace": "crawl4ai", "version": f"1.{minor}.0"} for minor in range(5)]}, entry)
        for key in ("id", "version"):
            invalid = copy.deepcopy(manifest)
            invalid["extension"][key] = "invalid"
            with self.assertRaises(ValueError): smoke.check_manifest(invalid, delivery)
