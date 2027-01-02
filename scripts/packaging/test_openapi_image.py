"""OpenAPI catalogue contracts; HTTP/policy fixtures run in the selected MSTest project."""
import unittest

import images
import smoke


class OpenApiImageContracts(unittest.TestCase):
    def test_catalogue_uses_openapi_identity_runtime_contributions_and_native_releases(self):
        entry = images.catalogue("openapi")
        self.assertEqual("0.1.0", entry["version"])
        self.assertEqual("Agentstration.Extensions.OpenApi", entry["extensionId"])
        self.assertEqual("Dockerfile.extension", entry["dockerfile"])
        self.assertEqual("extension-openapi", entry["imageName"])
        self.assertEqual("tests/Agentstration.Extensions.OpenApi.slnx", entry["testProject"])
        self.assertEqual({}, images.smoke_environment(entry), "Qualify startup before Instance operational configuration is supplied.")
        manifest = {"protocolVersion": "agentstration.io/v1",
                    "extension": {"id": "Agentstration.Extensions.OpenApi", "version": "0.1.0"},
                    "capabilities": {"aep.declarative-catalogue": {"version": "1.0", "endpoint": "/aep/declarative-catalogue"},
                                     "aep.declarative-catalogue.data-source-profiles": {"version": "1.0"}},
                    "contributions": {"schemaFormats": [{"id": "openapi.validation", "version": "1.0.0"}],
                                      "tools": [{"id": "openapi.contract.discover"}, {"id": "openapi.operation.invoke"}],
                                      "connectedServiceTypes": [{"id": "openapi"}],
                                      "connectedServiceOperationTypes": [{"id": "openapi-operation"}]}}
        smoke.check_manifest(manifest, {"extension": entry})
        inventory = {"extensionId": "Agentstration.Extensions.OpenApi", "extensionVersion": "0.1.0",
                     "catalogues": [{"namespace": "openapi", "version": f"1.{minor}.0"} for minor in range(5)]}
        smoke.check_declarative_catalogue(inventory, entry)
        inventory["catalogues"].pop()
        with self.assertRaisesRegex(ValueError, "releases are missing"):
            smoke.check_declarative_catalogue(inventory, entry)
        manifest["contributions"]["dataSourceProfileBundles"] = [{"id": "openapi-governed"}]
        with self.assertRaisesRegex(ValueError, "legacy bundle"):
            smoke.check_manifest(manifest, {"extension": entry})
        images.release_tag(entry, "extension/openapi/v0.1.0")
        with self.assertRaises(ValueError):
            images.release_tag(entry, "extension/foundry/v0.1.0")


if __name__ == "__main__":
    unittest.main()
