"""Tests of eng/sbom.py (run: python3 -m unittest discover -s eng/tests)."""
import base64, importlib.util, json, os, tempfile, unittest, zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("sbom", os.path.join(os.path.dirname(HERE), "sbom.py"))
sbom = importlib.util.module_from_spec(spec)
spec.loader.exec_module(sbom)

WHEN = "2026-12-25T00:00:00Z"


def nuspec(name, version, dependencies=(), licence='<license type="expression">MIT</license>'):
    inner = "".join(f'<dependency id="{d}" version="1.0.0" />' for d in dependencies)
    return (f'<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><id>{name}</id>'
            f'<version>{version}</version>{licence}<dependencies><group targetFramework="net11.0">{inner}</group></dependencies>'
            '</metadata></package>')


class Sbom(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = folder.name
        self.feed, self.cache = os.path.join(self.root, "feed"), os.path.join(self.root, "cache")
        os.makedirs(self.feed)

    def pack(self, name, dependencies=(), resolved=None, version="1.2.3"):
        """A .nupkg of ours, and the versions NuGet resolved for it: {name/version: [dependency ids]}."""
        with zipfile.ZipFile(os.path.join(self.feed, f"{name}.{version}.nupkg"), "w") as z:
            z.writestr(f"{name}.nuspec", nuspec(name, version, dependencies))
        resolved = resolved or {}
        for key, _ in resolved.items():
            directory = os.path.join(self.cache, key.lower())
            os.makedirs(directory, exist_ok=True)
            at, number = key.split("/")
            with open(os.path.join(directory, "p.nupkg.sha512"), "w", encoding="utf-8") as f:
                f.write(base64.b64encode(key.encode()).decode())
            with open(os.path.join(directory, "p.nuspec"), "w", encoding="utf-8") as f:
                f.write(nuspec(at, number))
        assets = os.path.join(self.root, "artifacts", "obj", name)
        os.makedirs(assets, exist_ok=True)
        with open(os.path.join(assets, "project.assets.json"), "w", encoding="utf-8") as f:
            json.dump({"targets": {"net11.0": {k: {"type": "package", "dependencies": {d: "1.0.0" for d in v}}
                                               for k, v in resolved.items()}},
                       "libraries": {k: {"path": k.lower()} for k in resolved}, "packageFolders": {self.cache: {}}}, f)

    def make(self, version="1.2.3"):
        return sbom.sbom(self.root, self.feed, version, WHEN)

    def edges(self):
        return {d["ref"]: d["dependsOn"] for d in self.make()["dependencies"]}

    def test_lists_ours_and_what_nuget_resolved(self):
        self.pack("Tarol.A", ["Lib"], {"Lib/2.0.0": ["Deep", "System.Pruned"], "Deep/3.0.0": []})
        self.pack("Tarol", ["Tarol.A"])
        bom = self.make()
        self.assertEqual([c["purl"] for c in bom["components"]],
                         ["pkg:nuget/Deep@3.0.0", "pkg:nuget/Lib@2.0.0", "pkg:nuget/Tarol.A@1.2.3", "pkg:nuget/Tarol@1.2.3"])
        lib = bom["components"][1]
        self.assertEqual(lib["hashes"][0]["content"], b"Lib/2.0.0".hex())
        self.assertEqual(lib["licenses"], [{"license": {"id": "MIT"}}])
        edges = self.edges()
        self.assertEqual(edges["pkg:nuget/Tarol@1.2.3"], ["pkg:nuget/Tarol.A@1.2.3"])
        self.assertEqual(edges["pkg:nuget/Lib@2.0.0"], ["pkg:nuget/Deep@3.0.0"])  # the pruned one is the shared framework's
        self.assertEqual(edges["pkg:github/clorat/tarol-net@v1.2.3"], ["pkg:nuget/Tarol.A@1.2.3", "pkg:nuget/Tarol@1.2.3"])
        self.assertEqual(bom, self.make())

    def test_two_packages_may_resolve_different_versions_below_the_same_dependency(self):
        self.pack("Tarol.A", ["Lib"], {"Lib/2.0.0": ["Deep"], "Deep/3.0.0": []})
        self.pack("Tarol.B", ["Lib"], {"Lib/2.0.0": ["Deep"], "Deep/4.0.0": []})
        self.assertEqual(self.edges()["pkg:nuget/Lib@2.0.0"], ["pkg:nuget/Deep@3.0.0", "pkg:nuget/Deep@4.0.0"])

    def test_refuses_what_it_cannot_identify(self):
        with self.assertRaisesRegex(SystemExit, "no package"):
            self.make()
        self.pack("Tarol.A", ["Lib"])
        with self.assertRaisesRegex(SystemExit, "Tarol.A needs Lib, which NuGet did not resolve"):
            self.make()
        with self.assertRaisesRegex(SystemExit, "Tarol.A is 1.2.3, the release is 1.2.4"):
            self.make("1.2.4")

    def test_reads_every_form_of_licence(self):
        def read(text):
            return sbom.nuspec_of(nuspec("X", "1.0.0", licence=text))[2]
        self.assertEqual(read('<license type="expression">MIT OR Apache-2.0</license>'), {"expression": "MIT OR Apache-2.0"})
        self.assertEqual(read('<license type="file">LICENSE.txt</license>'), {"license": {"name": "file: LICENSE.txt"}})
        self.assertEqual(read("<licenseUrl>https://x.test/l</licenseUrl>"),
                         {"license": {"name": "see URL", "url": "https://x.test/l"}})
        self.assertIsNone(read(""))


if __name__ == "__main__":
    unittest.main()
