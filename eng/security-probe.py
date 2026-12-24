#!/usr/bin/env python3
"""Attacks a running Tarol application over HTTP and fails when it lets something through.

usage: eng/security-probe.py <base url> --user-token-file <file>...
           [--operator-token-file <file>...] [--anonymous "POST /webhooks/x" ...] [--guarded "POST /hub/negotiate" ...]
           [--admin-prefix /tarol/admin/]

The endpoints come from the application's own OpenAPI document (/openapi/v1.json), so a new endpoint is probed without a
change here. Three groups of checks:

  1. authentication: every operation without a token, with a malformed one, an unsigned one (alg none), one whose payload was
     changed and one whose signature was changed. Each must be 401. An endpoint that is anonymous on purpose is named with
     --anonymous; one that the document does not list (the hub) with --guarded.
  2. authorization: every operation under --admin-prefix, called with an ordinary user's token, must be 403.
  3. hostile input: every operation with every token and broken bodies, ids and query values. None may answer 5xx, and no
     answer may contain a stack trace, SQL or a connection string.

Only the standard library. It writes to the application, so it is for throw-away instances only (security.yml starts one).
"""
import argparse
import base64
import collections
import http.client
import json
import pathlib
import re
import sys
import urllib.parse

METHODS = ("get", "post", "put", "patch", "delete")
UUID = "00000000-0000-4000-8000-000000000001"
LEAKS = re.compile(
    r"   at [\w.<>`]+\(|\bNpgsql(?:Exception|\.)|PostgresException|System\.\w+Exception|"
    r"\bSQLSTATE\b|Host=[^;\s]+;|Password=|/home/runner/|\.cs:line \d+")

# A value in a path segment or a query parameter.
VALUES = ["'", "' OR '1'='1", "1;SELECT pg_sleep(5)--", "%", "_", "..", "../../health", "a/b", "\\", "-1", "9" * 40, "NaN",
          "true", "[]", "{}", "$(id)", "<script>alert(1)</script>", "\r\nX-Injected: 1", "\u202e", "\U0001f4a5", "x" * 4000]

# A whole request body.
BODIES = {
    "empty": b"", "not json": b"{", "null": b"null", "array": b"[]", "number": b"1", "string": b'"x"',
    "invalid utf-8": b'{"a":"\xff\xfe"}', "deep nesting": b'{"a":' * 500 + b"1" + b"}" * 500,
    "duplicate and unknown members": b'{"id":1,"id":2,"__proto__":{"admin":true},"tenant":"other","actor":"admin"}',
    "over the size limit": b'{"a":"' + b"x" * 2_000_000 + b'"}',
}


class Probe:
    def __init__(self, base, send=None):
        self.url = urllib.parse.urlsplit(base)
        self.failures = []
        self.count = 0
        self.statuses = collections.Counter()  # of the hostile requests: only 401 and 403 would mean they reached nothing
        if send:
            self.send = send

    def send(self, method, target, token=None, body=None, content_type="application/json"):
        """One request; http.client sends the target as it is (urllib would normalise it)."""
        connection = http.client.HTTPConnection(self.url.hostname, self.url.port or 80, timeout=30)
        headers = {}
        if token is not None:
            headers["Authorization"] = f"Bearer {token}"
        if body is not None:
            headers["Content-Type"] = content_type
        try:
            connection.request(method, target, body=body, headers=headers)
            response = connection.getresponse()
            return response.status, response.read(1_000_000).decode("utf-8", "replace")
        except (BrokenPipeError, ConnectionResetError):
            if len(body or b"") < 1_000_000:
                raise
            return 413, ""  # Kestrel closes the connection on a body over the limit while it is still being sent
        finally:
            connection.close()

    def fail(self, what):
        self.failures.append(what)
        print(f"FAIL {what}")

    def expect(self, status, method, target, what, **request):
        self.count += 1
        got, _ = self.send(method, target, **request)
        if got != status:
            self.fail(f"{method} {target}: {what}: {got}, expected {status}")

    def survives(self, method, target, what, **request):
        self.count += 1
        try:
            status, text = self.send(method, target, **request)
        except (OSError, http.client.HTTPException) as e:
            self.fail(f"{method} {target[:120]}: {what}: no answer ({type(e).__name__})")
            return
        self.statuses[status] += 1
        if status >= 500:
            self.fail(f"{method} {target[:120]}: {what}: {status}")
        if leak := LEAKS.search(text):
            self.fail(f"{method} {target[:120]}: {what}: the answer shows internals ({leak.group(0)[:40]!r})")


def encode(part):
    return base64.urlsafe_b64encode(json.dumps(part).encode()).rstrip(b"=").decode()


def forged(token):
    """Tokens an API must refuse, made from a valid one."""
    header, payload, signature = token.split(".")
    claims = json.loads(base64.urlsafe_b64decode(payload + "=" * (-len(payload) % 4)))
    first = "A" if signature[0] != "A" else "B"
    return {
        "malformed token": "not-a-token",
        "unsigned token (alg none)": f"{encode({'alg': 'none', 'typ': 'JWT'})}.{payload}.",
        "changed payload": f"{header}.{encode({**claims, 'sub': 'admin'})}.{signature}",
        "changed signature": f"{header}.{payload}.{first}{signature[1:]}",
    }


def operations(document):
    """(METHOD, path template, a valid target, query parameter names, has a body) of every operation in a document."""
    for path, item in sorted(document["paths"].items()):
        for method in METHODS:
            if (operation := item.get(method)) is not None:  # {} is an operation too
                parameters = item.get("parameters", []) + operation.get("parameters", [])
                query = [p["name"] for p in parameters if p.get("in") == "query"]
                # a number where the route wants one: with a wrong type the route does not match, and 404 would hide the 401
                numbers = {p["name"] for p in parameters if p.get("in") == "path" and is_number(p.get("schema", {}))}
                valid = re.sub(r"\{([^}]+)\}", lambda m, n=numbers: "1" if m[1] in n else UUID, path)
                yield method.upper(), path, valid, query, "requestBody" in operation


def is_number(schema):
    types = schema.get("type", [])
    return "integer" in ([types] if isinstance(types, str) else types)


def fill(path, value):
    return re.sub(r"\{[^}]+\}", lambda _: urllib.parse.quote(value, safe=""), path)


def hostile(probe, token, method, path, valid, query, has_body):
    body = b"{}" if has_body else None
    if has_body:
        for what, broken in BODIES.items():
            probe.survives(method, valid, f"body: {what}", token=token, body=broken)
        probe.survives(method, valid, "body: wrong content type", token=token, body=b"<a/>", content_type="application/xml")
    for value in VALUES:
        if "{" in path:
            probe.survives(method, fill(path, value), "hostile id", token=token, body=body)
        for name in query:
            target = f"{valid}?{urllib.parse.quote(name)}={urllib.parse.quote(value, safe='')}"
            probe.survives(method, target, "hostile query value", token=token, body=body)


def run(probe, document, tokens, operators=(), anonymous=(), guarded=(), admin_prefix=None):
    found = list(operations(document))
    if not found:
        probe.fail("the OpenAPI document has no operations: nothing was probed")
    names = {f"{method} {path}" for method, path, _, _, _ in found}
    for name in anonymous:
        if name not in names:
            probe.fail(f"--anonymous {name}: no such operation (remove it, or it hides a renamed one)")

    targets = [(m, valid, b"{}" if body else None) for m, p, valid, _, body in found if f"{m} {p}" not in anonymous]
    targets += [(*name.split(" ", 1), None) for name in guarded]
    bad_tokens = forged(tokens[0])
    for method, target, body in targets:
        probe.expect(401, method, target, "no token", body=body)
        for what, bad in bad_tokens.items():
            probe.expect(401, method, target, what, token=bad, body=body)

    if admin_prefix:
        admin = [(m, valid) for m, p, valid, _, _ in found if p.startswith(admin_prefix)]
        if not admin:
            probe.fail(f"--admin-prefix {admin_prefix}: no such operation, so no admin endpoint was checked")
        for method, target in admin:
            for token in tokens:
                probe.expect(403, method, target, "an ordinary user", token=token)

    for token in (*tokens, *operators):
        for operation in found:
            hostile(probe, token, *operation)
    return found


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("base")
    parser.add_argument("--user-token-file", action="append", required=True,
                        help="an access token of an ordinary user (a file: not in the process list); repeat for each role")
    parser.add_argument("--operator-token-file", action="append", default=[],
                        help="a token that may use the admin endpoints: for hostile input only")
    parser.add_argument("--openapi", default="/openapi/v1.json")
    parser.add_argument("--anonymous", action="append", default=[], metavar="'METHOD /path'")
    parser.add_argument("--guarded", action="append", default=[], metavar="'METHOD /path'")
    parser.add_argument("--admin-prefix", metavar="/path/")
    args = parser.parse_args()
    tokens, operators = ([pathlib.Path(file).read_text(encoding="utf-8").strip() for file in files]
                         for files in (args.user_token_file, args.operator_token_file))

    probe = Probe(args.base)
    status, text = probe.send("GET", args.openapi)
    if status != 200:
        sys.exit(f"{args.openapi}: {status}")
    found = run(probe, json.loads(text), tokens, operators, args.anonymous, args.guarded, args.admin_prefix)
    print(f"{len(found)} operations, {probe.count} requests, {len(probe.failures)} failures; "
          f"answers to hostile input: {dict(sorted(probe.statuses.items()))}")
    sys.exit(1 if probe.failures else 0)


if __name__ == "__main__":
    main()
