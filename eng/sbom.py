#!/usr/bin/env python3
"""The software bill of materials of a release: CycloneDX 1.6, JSON (docs/architecture/release.md §2.2).

Usage: eng/sbom.py <feed> <version>     print the SBOM of the packed .nupkg files in <feed> to stdout

It is read from what was packed and resolved, never from the project files:
* one component per .nupkg: its SHA-512 is the hash of the file `publish` pushes, its dependencies are the .nuspec's;
* the other packages: the versions NuGet resolved for that package (artifacts/obj/<package>/project.assets.json), with the
  hash and licence of the package in the NuGet cache.
The same commit and packages give the same bytes: the timestamp is the commit's, the serial number comes from the content.
What the shared framework provides (Microsoft.AspNetCore.App) is not a package and not listed.
"""
import base64, glob, hashlib, json, os, re, subprocess, sys, uuid, xml.etree.ElementTree as ET, zipfile
from datetime import datetime, timezone

REPOSITORY = "https://github.com/CLorat/Tarol-Net"
FEED = "https://nuget.pkg.github.com/CLorat/index.json"


def purl(name, version):
    return f"pkg:nuget/{name}@{version}"


def nuspec_of(xml):
    """(id, version, licence component entry or None, [dependency ids]) of a .nuspec."""
    root = ET.fromstring(xml)
    for element in root.iter():
        element.tag = element.tag.rsplit("}", 1)[-1]  # the namespace differs by NuGet version
    meta = root.find("metadata")
    licence, url = meta.find("license"), meta.findtext("licenseUrl")
    entry = None
    if licence is not None and licence.get("type") == "expression":
        text = licence.text.strip()
        entry = {"license": {"id": text}} if re.fullmatch(r"[0-9A-Za-z.+-]+", text) else {"expression": text}
    elif licence is not None:  # a file in the package
        entry = {"license": {"name": f"file: {licence.text.strip()}"}}
    elif url:
        entry = {"license": {"name": "see URL", "url": url.strip()}}
    dependencies = sorted({d.get("id") for d in meta.iter("dependency")})
    return meta.findtext("id"), meta.findtext("version"), entry, dependencies


def component(name, version, sha512, licence):
    found = {"type": "library", "bom-ref": purl(name, version), "name": name, "version": version,
             "hashes": [{"alg": "SHA-512", "content": sha512}]}
    if licence:
        found["licenses"] = [licence]
    found["purl"] = purl(name, version)
    return found


def cached(folders, path, name, version):
    """The component of a package in the NuGet cache. Its .nupkg.sha512 is the hash of the file; the one in
    project.assets.json leaves the signature out, so it matches no file."""
    for folder in folders:
        directory = os.path.join(folder, path)
        hashes = glob.glob(os.path.join(directory, "*.nupkg.sha512"))
        if hashes:
            with open(hashes[0], encoding="utf-8") as f:
                sha512 = base64.b64decode(f.read().strip()).hex()
            with open(glob.glob(os.path.join(directory, "*.nuspec"))[0], "rb") as f:
                return component(name, version, sha512, nuspec_of(f.read())[2])
    raise SystemExit(f"sbom: {name} {version} is not in the NuGet cache ({', '.join(folders)})")


def resolved(root, package):
    """What NuGet resolved for a package: {lower-case id: (id, version, path, [dependency ids])}, and the cache folders."""
    path = os.path.join(root, "artifacts", "obj", package, "project.assets.json")
    with open(path, encoding="utf-8") as f:
        assets = json.load(f)
    (target,) = [t for name, t in assets["targets"].items() if "/" not in name]  # the framework, without a runtime
    found = {}
    for key, value in target.items():
        name, version = key.split("/")
        if value["type"] == "package":
            found[name.lower()] = (name, version, assets["libraries"][key]["path"], sorted(value.get("dependencies", {})))
    return found, list(assets["packageFolders"])


def sbom(root, feed, version, timestamp):
    packages = {}
    for path in sorted(glob.glob(os.path.join(feed, "*.nupkg"))):
        with zipfile.ZipFile(path) as z:
            spec = nuspec_of(z.read(next(n for n in z.namelist() if n.endswith(".nuspec") and "/" not in n)))
        with open(path, "rb") as f:
            packages[spec[0].lower()] = (*spec, hashlib.sha512(f.read()).hexdigest())
    if not packages:
        raise SystemExit(f"sbom: no package in {feed}")
    components, edges = {}, {}
    for name, found, licence, dependencies, sha512 in packages.values():
        if found != version:
            raise SystemExit(f"sbom: {name} is {found}, the release is {version}")
        own = component(name, found, sha512, licence)
        own["externalReferences"] = [{"type": "distribution", "url": FEED}]
        components[own["bom-ref"]] = own
        edges[own["bom-ref"]] = set()
        third, folders = resolved(root, name)
        # walked per package: two packages may resolve the same dependency's dependencies to different versions
        seen, waiting = set(), [(own["bom-ref"], dependencies)]
        while waiting:
            parent, wanted = waiting.pop()
            for dependency in wanted:
                key = dependency.lower()
                if key in packages:
                    edges[parent].add(purl(packages[key][0], packages[key][1]))
                    continue
                if key not in third:
                    if parent == own["bom-ref"]:
                        raise SystemExit(f"sbom: {name} needs {dependency}, which NuGet did not resolve")
                    continue  # the shared framework provides it: NuGet prunes it
                real, at, path, more = third[key]
                this = purl(real, at)
                edges[parent].add(this)
                if this in seen:
                    continue
                seen.add(this)
                if this not in components:
                    components[this] = cached(folders, path, real, at)
                edges.setdefault(this, set())
                waiting.append((this, more))
    top = f"pkg:github/clorat/tarol-net@v{version}"
    edges[top] = {purl(p[0], p[1]) for p in packages.values()}
    body = {
        "metadata": {
            "timestamp": timestamp,
            "component": {"type": "framework", "bom-ref": top, "name": "Tarol-Net", "version": version,
                          "licenses": [{"license": {"id": "AGPL-3.0-only"}}], "purl": top,
                          "externalReferences": [{"type": "vcs", "url": REPOSITORY}]},
        },
        "components": [components[k] for k in sorted(components)],
        "dependencies": [{"ref": k, "dependsOn": sorted(edges[k])} for k in sorted(edges)],
    }
    serial = uuid.uuid5(uuid.NAMESPACE_URL, json.dumps(body, sort_keys=True))
    return {"$schema": "http://cyclonedx.org/schema/bom-1.6.schema.json", "bomFormat": "CycloneDX", "specVersion": "1.6",
            "serialNumber": f"urn:uuid:{serial}", "version": 1, **body}


def main(argv):
    if len(argv) != 2:
        sys.exit(__doc__)
    root = os.environ.get("TAROL_ROOT", os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
    commit = subprocess.run(["git", "-C", root, "log", "-1", "--format=%ct"], check=True, capture_output=True, text=True)
    timestamp = datetime.fromtimestamp(int(commit.stdout), timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    json.dump(sbom(root, argv[0], argv[1], timestamp), sys.stdout, indent=2, ensure_ascii=False)
    print()
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
