#!/usr/bin/env python3
"""The two ends of the nightly ZAP scan (.github/workflows/zap.yml).

usage: zap.py prepare <base url> <out: openapi.json> [name=value ...]
       zap.py report <zap.json> <out: zap.sarif> [--location <file in the repository>]

prepare  downloads the application's OpenAPI document for ZAP. .NET 11 writes version 3.2, ZAP 2.17 reads up to 3.1, so the
         version is lowered (what 3.2 adds is not used here). name=value gives a path parameter a real value: with an id that
         exists the scan reaches the handlers, with a made-up one it stops at 400 or 404.
report   writes ZAP's alerts as SARIF for code scanning and fails on a medium or high one. The log names only the rule and the
         number of places: it is public, code scanning alerts are not.
"""
import argparse
import hashlib
import json
import pathlib
import re
import sys
import urllib.parse
import urllib.request

UUID = re.compile(r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
METHODS = ("get", "post", "put", "patch", "delete")
RISKS = {"1": ("low", "note", "3.0"), "2": ("medium", "warning", "5.0"), "3": ("high", "error", "8.0")}  # "0": informational


def prepare(document, examples):
    if document["openapi"].startswith("3.2"):
        document["openapi"] = "3.1.1"
    unused = set(examples)
    for item in document["paths"].values():
        for operation in (item, *(item[m] for m in METHODS if m in item)):
            for parameter in operation.get("parameters", []):
                if parameter.get("in") == "path" and parameter.get("name") in examples:
                    parameter["example"] = examples[parameter["name"]]
                    unused.discard(parameter["name"])
    if unused:
        sys.exit(f"no path parameter is named {', '.join(sorted(unused))}")
    return document


def report(zap, location):
    """(SARIF, [(risk, rule name, places)], failed)"""
    rules, results, lines = [], [], []
    for site in zap["site"]:
        for alert in site["alerts"]:
            if alert["riskcode"] not in RISKS:
                continue
            risk, level, severity = RISKS[alert["riskcode"]]
            rule = f"zap/{alert['alertRef']}"
            rules.append({
                "id": rule, "name": alert["name"], "shortDescription": {"text": alert["name"]},
                "helpUri": f"https://www.zaproxy.org/docs/alerts/{alert['alertRef']}/",
                "help": {"text": f"{alert['desc']}\n\n{alert['solution']}"},
                "properties": {"security-severity": severity, "tags": ["security", "zap"]}})
            places = {}
            for instance in alert["instances"]:
                path = UUID.sub("{id}", urllib.parse.urlsplit(instance["uri"]).path)  # a new id every night is the same alert
                places.setdefault((instance["method"], path, instance.get("param", "")), instance)
            for (method, path, param), instance in sorted(places.items()):
                detail = "".join(f", {what}: {instance[key]}" for what, key in (("parameter", "param"), ("attack", "attack"), ("evidence", "evidence"))
                                 if instance.get(key))
                results.append({
                    "ruleId": rule, "level": level, "message": {"text": f"{alert['name']}: {method} {path}{detail}"[:1000]},
                    # code scanning takes only files of the repository: the endpoint is in the message
                    "locations": [{"physicalLocation": {"artifactLocation": {"uri": location}, "region": {"startLine": 1}}}],
                    "partialFingerprints": {"primaryLocationLineHash":
                                            hashlib.sha256(f"{rule} {method} {path} {param}".encode()).hexdigest()[:16] + ":1"}})
            lines.append((risk, alert["name"], len(places)))
    sarif = {"$schema": "https://json.schemastore.org/sarif-2.1.0.json", "version": "2.1.0", "runs": [{
        "tool": {"driver": {"name": "ZAP", "version": zap.get("@version", ""), "informationUri": "https://www.zaproxy.org/",
                            "rules": rules}}, "results": results}]}
    return sarif, lines, any(risk != "low" for risk, _, _ in lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    p = commands.add_parser("prepare")
    p.add_argument("base")
    p.add_argument("out")
    p.add_argument("examples", nargs="*", metavar="name=value")
    r = commands.add_parser("report")
    r.add_argument("zap")
    r.add_argument("out")
    r.add_argument("--location", default="samples/Sagas/Api/Program.cs")
    args = parser.parse_args()
    if args.command == "prepare":
        with urllib.request.urlopen(f"{args.base}/openapi/v1.json", timeout=30) as response:
            document = json.load(response)
        pathlib.Path(args.out).write_text(json.dumps(prepare(document, dict(e.split("=", 1) for e in args.examples))), encoding="utf-8")
        return
    sarif, lines, failed = report(json.loads(pathlib.Path(args.zap).read_text(encoding="utf-8")), args.location)
    pathlib.Path(args.out).write_text(json.dumps(sarif, indent=1), encoding="utf-8")
    for risk, name, places in lines:
        print(f"{risk}: {name} ({places})")
    print("medium or high alerts: see code scanning" if failed else "no medium or high alert")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
