"""Tests of eng/security-probe.py against a small fake application: a safe one passes, each hole is reported."""
import contextlib, importlib.util, io, os, unittest

HERE = os.path.dirname(os.path.abspath(__file__))
spec = importlib.util.spec_from_file_location("security_probe", os.path.join(os.path.dirname(HERE), "security-probe.py"))
probe_script = importlib.util.module_from_spec(spec)
spec.loader.exec_module(probe_script)

USER = f"{probe_script.encode({'alg': 'RS256'})}.{probe_script.encode({'sub': 'bob'})}.c2lnbmF0dXJl"
ID = {"name": "id", "in": "path", "schema": {"type": "string", "format": "uuid"}}
DOCUMENT = {"paths": {
    "/things": {"get": {"parameters": [{"name": "text", "in": "query"}]}, "post": {"requestBody": {}}},
    "/things/{id}": {"parameters": [ID], "get": {}},
    "/admin/dead/{id}": {"get": {"parameters": [{"name": "id", "in": "path", "schema": {"type": ["integer", "string"]}}]}},
    "/hooks/pay": {"post": {"requestBody": {}}},
}}


def safe(method, target, token=None, body=None, content_type=None):
    if target == "/hooks/pay":
        return 400, ""
    if token != USER:
        return 401, ""
    return (403, "") if target.startswith("/admin/") else (400, '{"title":"invalid"}')


def failures(app, anonymous=("POST /hooks/pay",), guarded=("POST /hub",), admin_prefix="/admin/", document=DOCUMENT):
    probe = probe_script.Probe("http://localhost", app)
    with contextlib.redirect_stdout(io.StringIO()):
        probe_script.run(probe, document, [USER], [], anonymous, guarded, admin_prefix)
    return "\n".join(probe.failures)


def hole(when, answer):
    """The safe application with one hole."""
    return lambda method, target, **request: answer if when(method, target, **request) else safe(method, target, **request)


class SecurityProbe(unittest.TestCase):
    def test_a_safe_application_passes(self):
        self.assertEqual("", failures(safe))

    def test_an_endpoint_without_authorization(self):
        self.assertIn("GET /things: no token: 200, expected 401",
                      failures(hole(lambda m, t, token=None, **_: t == "/things" and token is None, (200, ""))))

    def test_an_unlisted_endpoint_without_authorization(self):
        self.assertIn("POST /hub: no token", failures(hole(lambda m, t, token=None, **_: t == "/hub" and token is None, (200, ""))))

    def test_an_unsigned_token(self):
        self.assertIn("unsigned token", failures(hole(lambda m, t, token=None, **_: (token or "").endswith("."), (200, ""))))

    def test_a_signature_that_is_not_checked(self):
        found = failures(hole(lambda m, t, token=None, **_: (token or "").count(".") == 2 and not token.endswith("."), (200, "")))
        self.assertIn("changed payload", found)
        self.assertIn("changed signature", found)

    def test_an_admin_endpoint_open_to_users(self):
        self.assertIn("GET /admin/dead/1: an ordinary user: 200, expected 403",
                      failures(hole(lambda m, t, token=None, **_: t == "/admin/dead/1" and token == USER, (200, ""))))

    def test_a_server_error_on_hostile_input(self):
        self.assertIn("hostile query value: 500", failures(hole(lambda m, t, **_: "text=%27" in t, (500, ""))))
        self.assertIn("body: deep nesting: 500", failures(hole(lambda m, t, body=None, **_: (body or b"").startswith(b'{"a":{"a"'), (500, ""))))

    def test_an_answer_that_shows_internals(self):
        text = "Npgsql.PostgresException: 22P02\n   at Npgsql.Internal.NpgsqlConnector.Read()"
        self.assertIn("shows internals", failures(hole(lambda m, t, **_: t.startswith("/things/%27"), (400, text))))

    def test_a_connection_that_breaks(self):
        def app(method, target, **request):
            if "text=" in target:
                raise ConnectionResetError
            return safe(method, target, **request)
        self.assertIn("no answer (ConnectionResetError)", failures(app))

    def test_nothing_probed_is_a_failure(self):
        self.assertIn("nothing was probed", failures(safe, anonymous=(), admin_prefix=None, document={"paths": {}}))
        self.assertIn("no admin endpoint was checked", failures(safe, admin_prefix="/renamed/"))
        self.assertIn("no such operation", failures(safe, anonymous=("POST /hooks/pay", "POST /hooks/old")))


if __name__ == "__main__":
    unittest.main()
