"""Shows that image_look.py refuses. Each mistake is made alone, in an image that is right otherwise."""

import base64
import contextlib
import copy
import datetime
import hashlib
import io
import json
import pathlib
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest
import urllib.error
import zlib

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parent))
import image_look as look
import stale

COMMIT = "a" * 40
HASH = "sha512-" + "x" * 86 + "=="
CERTIFICATE = b"-----BEGIN CERTIFICATE-----"
LICENCE = b"Apache License" * 20
STAMP = f"1.0.0+{COMMIT}".encode()
# Put together at run time, so that a check of these sources does not take the made-up folders for real ones.
PERSON = "somebody"
LOCKS = {"api": {("Npgsql", "10.0.3"): HASH}, "worker": {("Npgsql", "10.0.3"): HASH}, "lambda": {("Amazon.Lambda.Core", "3.4.0"): HASH, ("AWSSDK.Core", "4.1.1.3"): HASH}, "google": {}}
LOCKS["healer"] = LOCKS["lambda"]
# Ours in each program beside itself: what is shared, and what speaks to the database.
SHARED = {"api": ("Platform.Core", "Platform.Data"), "worker": ("Platform.Core", "Platform.Data"), "lambda": ("Platform.Core",), "google": ("Platform.Core",), "healer": ("Platform.Healer",)}
ENV = ["PATH=/usr/bin", "APP_UID=1654", "ASPNETCORE_HTTP_PORTS=8080", "DOTNET_VERSION=10.0.15"]


def fingerprint(data):
    return f"sha256:{hashlib.sha256(data).hexdigest()}"


def text(*words):
    return b"MZ" + b"".join(word.encode("utf-16-le") for word in words)


def packed(*texts):
    """As a compiler packs the sources that it made itself."""
    result = b""
    for one in texts:
        pack = zlib.compressobj(wbits=-15)
        result += len(one).to_bytes(4, "little") + pack.compress(one) + pack.flush()
    return result


def symbols(stamp=STAMP, more=b""):
    return b"BSJB" + packed(b"global using System;", b"[assembly: Version(" + stamp + b")]") + more


def layer(*members):
    """Each member: name, bytes or None for a folder, and what is different about it."""
    buffer = io.BytesIO()
    with tarfile.open(fileobj=buffer, mode="w") as tar:
        for name, data, *other in members:
            one = tarfile.TarInfo(name)
            one.type, one.mode = (tarfile.DIRTYPE, 0o755) if data is None else (tarfile.REGTYPE, 0o644)
            one.size = len(data or b"")
            for key, value in (other[0] if other else {}).items():
                setattr(one, key, value)
            tar.addfile(one, io.BytesIO(data or b""))
    return buffer.getvalue()


def behind(data, more):
    """The same layer with more where Python stops reading it."""
    with tarfile.open(fileobj=io.BytesIO(data)) as tar:
        tar.getmembers()
        end = tar.offset
    return data[:end] + more + b"\0" * 1024


def unreadable(name, data):
    """A head that Python cannot read and Docker can: a number that begins with a byte it does not know."""
    one = tarfile.TarInfo(name)
    one.size = len(data)
    head = bytearray(one.tobuf(tarfile.USTAR_FORMAT))
    head[329:337] = b"\x81" + b"\0" * 7
    head[148:156] = b" " * 8
    head[148:156] = b"%06o\0 " % sum(head)
    return bytes(head) + data + b"\0" * (-len(data) % 512)


def program(name, core=("order.placed",), data=("select pg_advisory_xact_lock",), packages=None, frameworks=("Microsoft.NETCore.App", "Microsoft.AspNetCore.App"), version="10.0.0", stamp=STAMP, database=True):
    libraries = {f"{name}/1.0.0": {"type": "project", "sha512": ""}}
    libraries |= {f"{package}/{number}": {"type": "package", "sha512": value} for (package, number), value in ({("Npgsql", "10.0.3"): HASH} if packages is None else packages).items()}
    files = {
        f"{name}.dll": text("PLATFORM_DATABASE") + stamp,
        f"{name}.runtimeconfig.json": json.dumps({"runtimeOptions": {"frameworks": [{"name": one, "version": version} for one in frameworks]}}).encode(),
        f"{name}.deps.json": json.dumps({"targets": {".NETCoreApp,Version=v10.0": {key: {"runtime": {f"lib/net10.0/{key.split('/')[0]}.dll": {}}} for key in libraries}}, "libraries": libraries}).encode(),
        "Platform.Core.dll": text(*core) + stamp, "Platform.Data.dll": text(*data) + stamp, **{f"{package}.dll": text() for package, _ in ({("Npgsql", "10.0.3"): HASH} if packages is None else packages)},
        f"{name}.pdb": symbols(stamp), "Platform.Core.pdb": symbols(stamp), "Platform.Data.pdb": symbols(stamp),
    }
    return files if database else {key: value for key, value in files.items() if not key.startswith(("Platform.Data.", "Npgsql."))}


def fresh(part, **how):
    """A program as it has to be: the receiver for AWS on Lambda's .NET, with AWS's package and nothing of the database; the
    receiver for Google on ASP.NET, with no package and nothing of the database; the healer as the first, without the core."""
    if part in ("lambda", "healer"):
        how = {"frameworks": ("Microsoft.NETCore.App",), "packages": LOCKS["lambda"], "database": False} | how
    if part == "google":
        how = {"packages": {}, "database": False} | how
    files = program(look.PROGRAMS[part], **how)
    if part == "api":
        files[f"{look.PROGRAMS[part]}.staticwebassets.endpoints.json"] = b'{"Version":1}'
    if part == "healer":
        files = {name.replace("Platform.Core.", "Platform.Healer."): data for name, data in files.items()}
    return files


def saved(path, *layers, tag=look.TAG):
    """A file as "docker save" writes it, with nothing but what is needed to get at the files."""
    config = json.dumps({"rootfs": {"diff_ids": [fingerprint(one) for one in layers]}}).encode()
    names = [f"blobs/sha256/{number}" for number in range(len(layers))]
    settings = f"blobs/sha256/{fingerprint(config)[7:]}"
    manifest = json.dumps([{"Config": settings, "RepoTags": [tag], "Layers": names}]).encode()
    path.write_bytes(layer(("manifest.json", manifest), (settings, config), *zip(names, layers)))


class Same(unittest.TestCase):
    """The program files of the image, and those of a second build: the very same, or refused."""

    FILES = {"api/Platform.Api.dll": b"api", "lambda/Platform.Lambda.pdb": b"symbols", "licenses/LICENSE": b"licence"}

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = pathlib.Path(folder.name)
        self.image, self.again = self.root / "image.tar", self.root / "again"
        self.again.mkdir()
        saved(self.image, layer(("usr/bin/dotnet", b"below")), layer(("app/", None), ("app/api/", None), *((f"app/{name}", data) for name, data in self.FILES.items())))
        for name, data in self.FILES.items():
            self.write(name, data)

    def write(self, name, data):
        (self.again / name).parent.mkdir(parents=True, exist_ok=True)
        (self.again / name).write_bytes(data)

    def compare(self, listed=None):
        out, log = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(log):
            done = look.main([str(self.image), "--same", json.dumps(look.listed(self.again)) if listed is None else listed])
        return done, out.getvalue() + log.getvalue()

    def refused(self, *words, listed=None):
        done, said = self.compare(listed)
        self.assertEqual(done, 1, said)
        for word in words:
            self.assertIn(word, said)

    def test_the_very_same(self):
        done, said = self.compare()
        self.assertEqual(done, 0, said)
        self.assertIn("3 files", said)

    def test_one_other_byte(self):
        self.write("api/Platform.Api.dll", b"apj")
        self.refused("other bytes: api/Platform.Api.dll")

    def test_one_file_more(self):
        self.write("api/more.dll", b"more")
        self.refused("only in the second build: api/more.dll")

    def test_one_file_missing(self):
        (self.again / "licenses/LICENSE").unlink()
        self.refused("only in the image: licenses/LICENSE")

    def test_an_empty_folder(self):
        for name in self.FILES:
            (self.again / name).unlink()
        with self.assertRaisesRegex(look.Refused, "no file"):
            look.listed(self.again)
        with self.assertRaisesRegex(look.Refused, "no file"):
            look.listed(self.root / "nowhere")

    def test_a_link_in_the_second_build(self):
        (self.again / "api/link.dll").symlink_to("Platform.Api.dll")
        with self.assertRaisesRegex(look.Refused, "not a plain file"):
            look.listed(self.again)

    def test_no_list_of_the_second_build(self):
        for listed in ("", "{}", "[]", "null", "not a list"):
            with self.subTest(listed):
                self.refused("second build", listed=listed)

    def test_an_image_without_files(self):
        saved(self.image, layer(("usr/bin/dotnet", b"below")))
        self.refused("only in the second build")
        self.refused("second build", listed="{}")

    def test_the_last_layer_counts(self):
        saved(self.image, layer(*((f"app/{name}", data) for name, data in self.FILES.items())), layer(("app/api/Platform.Api.dll", b"later")))
        self.refused("other bytes: api/Platform.Api.dll")


class Again(unittest.TestCase):
    """again.py, with stand-ins for dotnet and docker: what it builds, and what it says about it."""

    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = pathlib.Path(folder.name).resolve() / "repo"
        shutil.copytree(look.ROOT / ".github/scripts", self.root / ".github/scripts", ignore=shutil.ignore_patterns("__pycache__"))
        for name in ("certificates/a.pem", "licenses/a.txt", "LICENSE"):
            (self.root / name).parent.mkdir(exist_ok=True)
            (self.root / name).write_text(name)
        shutil.copyfile(look.ROOT / "NOTICE", self.root / "NOTICE")
        tools = self.root.parent / "bin"
        tools.mkdir()
        (tools / "dotnet").write_text('''#!/bin/bash
echo "CI=$CI dotnet $*" >> "$CALLS"
echo "noise from dotnet"
case "$2" in "$FAIL") exit 1;; esac
while [ "$1" != --output ]; do shift; done
name="$(basename "$2")"
mkdir -p "$2"
case "$name" in api) n=Platform.Api;; worker) n=Platform.Worker;; lambda) n=Platform.Lambda;; google) n=Platform.Google;; *) n=Platform.HealerAws;; esac
echo "$name" > "$2/$n.dll"
echo starter > "$2/$n"
''')
        (tools / "docker").write_text('#!/bin/bash\necho "docker $*" >> "$CALLS"\necho "noise from docker"\n')
        for tool in tools.iterdir():
            tool.chmod(0o755)
        self.calls = self.root.parent / "calls"
        self.environment = {"PATH": f"{tools}:/usr/bin:/bin", "CALLS": str(self.calls)}

    def run_it(self, fail=""):
        # From another folder: it has to find its own.
        return subprocess.run([sys.executable, str(self.root / ".github/scripts/again.py")], cwd=self.root.parent, env=self.environment | {"FAIL": fail}, capture_output=True, text=True, timeout=60)

    def test_it_says_what_it_built(self):
        # What an earlier build left behind is not taken along.
        (self.root / "build/release/api").mkdir(parents=True)
        (self.root / "build/release/api/left.dll").write_text("left")
        done = self.run_it()
        self.assertEqual(done.returncode, 0, done.stderr)
        self.assertEqual(done.stdout.count("\n"), 1, done.stdout)
        name, _, listed = done.stdout.strip().partition("=")
        self.assertEqual(name, "files")
        self.assertEqual(sorted(json.loads(listed)), ["api/Platform.Api.dll", "certificates/a.pem", "google/Platform.Google.dll", "healer/Platform.HealerAws.dll",
                                                      "lambda/Platform.Lambda.dll", "licenses/LICENSE", "licenses/NOTICE", "licenses/a.txt", "worker/Platform.Worker.dll"])

    def test_it_builds_as_the_tests_do(self):
        self.assertEqual(self.run_it().returncode, 0)
        calls = self.calls.read_text().splitlines()
        tests = (look.ROOT / ".github/scripts/tests.sh").read_text(encoding="utf-8")
        self.assertIn('dotnet publish "$project" --configuration Release --verbosity quiet --artifacts-path build/r --output "build/release/$part"\n', tests)
        self.assertEqual(calls[:5], [f"CI=true dotnet publish src/{name} --configuration Release --verbosity quiet --artifacts-path build/r --output build/release/{part}" for part, name in look.PROGRAMS.items()])
        self.assertEqual(len(calls), 6)
        self.assertTrue(calls[5].startswith("docker build "), calls[5])
        parts = " ".join(look.PROGRAMS)
        self.assertIn(f"for part in {parts}; do", tests)

    def test_nothing_is_said_when_a_build_fails(self):
        done = self.run_it(fail="src/Platform.Google")
        self.assertNotEqual(done.returncode, 0)
        self.assertEqual(done.stdout, "")


class Pinned(unittest.TestCase):
    """The SDK and the base of the image are of one release of .NET, and no other SDK is taken."""

    # From https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json: the runtime that each SDK came with.
    CAME_WITH = {"10.0.405": "10.0.16"}
    # From the same list: the day on which each version of .NET was released.
    RELEASED = {"10.0.16": "2026-12-08"}

    def test_global_json_and_the_dockerfile_agree(self):
        sdk = json.loads((look.ROOT / "global.json").read_text(encoding="utf-8"))["sdk"]
        self.assertEqual(sdk["rollForward"], "disable")
        line = next(line for line in (look.ROOT / "Dockerfile").read_text(encoding="utf-8").splitlines() if line.startswith("FROM "))
        self.assertEqual(look.FROM.fullmatch(line).group(3), self.CAME_WITH.get(sdk["version"]))


def logging_declarations(files):
    """Where the declarations stand that hold a [LoggerMessage], by project. files: the text of each file by its path below src."""
    found = {}
    for name, text in files.items():
        declaration = None
        for number, line in enumerate(text.splitlines()):
            if re.match(r"[\w ]*\b(class|struct|record|interface)\s+\w", line.strip()):
                declaration = (name, number)
            elif line.strip().startswith("[LoggerMessage"):
                found.setdefault(name.partition("/")[0], set()).add(declaration)
    return found


class Logging(unittest.TestCase):
    """The generator of .NET 10.0 writes the declarations that hold a [LoggerMessage] in another order at each build. With more
    than one in a project two builds give other bytes, and often only by chance: so it is looked for in the sources."""

    def test_one_declaration_in_each_project(self):
        root = look.ROOT / "src"
        files = {path.relative_to(root).as_posix(): path.read_text(encoding="utf-8-sig") for path in root.rglob("*.cs") if not {"bin", "obj"} & set(path.parts)}
        found = logging_declarations(files)
        self.assertIn("Platform.Data", found)
        self.assertEqual({project: sorted(places) for project, places in found.items() if len(places) > 1}, {})

    def test_a_second_one_is_seen(self):
        one = "static partial class Log\n{\n    [LoggerMessage(\"a\")]\n    static partial void A();\n\n    [LoggerMessage(\"b\")]\n    static partial void B();\n}\n"
        self.assertEqual(len(logging_declarations({"P/Log.cs": one})["P"]), 1)
        for what, files in {"in the same file": {"P/Log.cs": one + one}, "in another file": {"P/Log.cs": one, "P/Other.cs": "public sealed partial class Other(int one)\n{\n    [LoggerMessage(\"c\")]\n    partial void C();\n}\n"}}.items():
            with self.subTest(what):
                self.assertEqual(len(logging_declarations(files)["P"]), 2)


class Stale(unittest.TestCase):
    """stale.py, with a list of releases that is made up."""

    TODAY = datetime.date(2027, 2, 1)

    def look(self, *releases, pinned="10.0.16", data=None, released=datetime.date(2027, 1, 1)):
        listed = [{"release-version": version, "release-date": date, "security": security} for version, date, security in (("10.0.16", "2026-12-08", True), *releases)]
        data = json.dumps({"releases": listed}).encode() if data is None else data

        def fetch():
            if isinstance(data, Exception):
                raise data
            return data

        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            done = stale.check(pinned, released, self.TODAY, fetch)
        return done, out.getvalue()

    def test_up_to_date(self):
        done, said = self.look()
        self.assertEqual(done, 0, said)
        self.assertNotIn("::warning::", said)

    def test_a_security_release_for_longer_than_two_weeks(self):
        done, said = self.look(("10.0.17", "2027-01-17", True), ("10.0.18", "2027-01-30", True))
        self.assertEqual(done, 1, said)
        self.assertIn("since 2027-01-17. The newest is 10.0.18.", said)

    def test_two_weeks_are_given(self):
        done, said = self.look(("10.0.17", "2027-01-18", True))
        self.assertEqual(done, 0, said)
        self.assertIn("::warning::", said)

    def test_what_is_no_security_release_or_older_or_a_preview_does_not_count(self):
        for release in (("10.0.17", "2027-01-01", False), ("10.0.15", "2026-11-10", True), ("10.0.17-rc.1", "2027-01-01", True), ("10.0.9", "2026-06-09", True)):
            with self.subTest(release):
                self.assertEqual(self.look(release)[0], 0)

    def test_the_list_cannot_be_read(self):
        for data in (urllib.error.URLError("no way there"), TimeoutError(), ConnectionResetError(), b"<html>away for a moment</html>"):
            with self.subTest(data):
                done, said = self.look(data=data)
                self.assertEqual(done, 0, said)
                self.assertIn("::warning::", said)

    def test_a_list_that_cannot_be_read_and_an_old_pin(self):
        gone = urllib.error.URLError("no way there")
        # TODAY is 1 February: 60 days back is 3 December.
        self.assertEqual(self.look(data=gone, released=datetime.date(2026, 12, 3))[0], 0)
        done, said = self.look(data=gone, released=datetime.date(2026, 12, 2))
        self.assertEqual(done, 1, said)
        self.assertIn("::error::", said)
        # With a list that can be read, the age of the pin alone says nothing.
        self.assertEqual(self.look(released=datetime.date(2026, 1, 1))[0], 0)

    def test_a_list_that_says_nothing_about_us(self):
        for data in (b"{}", b"[]", json.dumps({"releases": []}).encode(), json.dumps({"releases": [{"version": "10.0.16"}]}).encode()):
            with self.subTest(data):
                self.assertEqual(self.look(data=data)[0], 1)
        self.assertEqual(self.look(pinned="10.0.99")[0], 1)

    def test_what_is_pinned_here(self):
        version = Pinned.CAME_WITH[json.loads((look.ROOT / "global.json").read_text(encoding="utf-8"))["sdk"]["version"]]
        self.assertEqual(stale.pinned(), (version, datetime.date.fromisoformat(Pinned.RELEASED[version])))

    def test_no_release_date_for_the_pin(self):
        line = "FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble-chiseled@sha256:" + "0" * 64
        self.assertEqual(stale.pinned("# .NET 10.0.16 was released on 2026-12-08.\n" + line)[1], datetime.date(2026, 12, 8))
        for text in (line, "# .NET 10.0.15 was released on 2026-11-10.\n" + line):
            with self.subTest(text), self.assertRaises(look.Refused):
                stale.pinned(text)


class Looked(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.path = pathlib.Path(folder.name) / "image.tar"
        self.roots = {name: f"root of {name}".encode() for name in look.ROOTS}
        bundle = b"".join(b"# " + name.encode() + b"\n-----BEGIN CERTIFICATE-----\n" + base64.encodebytes(data) + b"-----END CERTIFICATE-----\n" for name, data in self.roots.items())
        self.below = [layer(("usr/", None), ("usr/bin/", None), ("usr/bin/dotnet", b"dotnet")),
                      layer(("etc/", None), ("etc/passwd", b"app"), ("etc/ssl/", None), ("etc/ssl/certs/", None), ("etc/ssl/certs/ca-certificates.crt", bundle), ("var/lib/dpkg/", None), ("var/lib/dpkg/status", b"x"))]
        self.base = {"os": "linux", "architecture": "amd64", "config": {"Env": list(ENV)}, "rootfs": {"diff_ids": [fingerprint(one) for one in self.below]}}
        self.programs = {part: fresh(part) for part in look.PROGRAMS}
        self.certificates = {"aws-rds-eu-west-2.pem": CERTIFICATE}
        roots = look.ROOTS
        look.ROOTS = {name: fingerprint(data) for name, data in self.roots.items()}
        self.addCleanup(setattr, look, "ROOTS", roots)
        known = look.CERTIFICATES
        look.CERTIFICATES = {"app/certificates/aws-rds-eu-west-2.pem": fingerprint(CERTIFICATE)}
        self.addCleanup(setattr, look, "CERTIFICATES", known)
        self.licences = {"LICENSE": LICENCE, "NOTICE": b"webhook-platform\nCopyright 2026 A Name\n", "npgsql.txt": b"Npgsql" * 50, "awssdk.core.txt": b"AWS SDK " * 50, "amazon.lambda.core.txt": b"AWS Lambda " * 50}
        apache = look.APACHE
        look.APACHE = fingerprint(LICENCE)
        self.addCleanup(setattr, look, "APACHE", apache)
        self.more = []
        self.config = {
            "os": "linux", "architecture": "amd64",
            "config": {
                "User": "1654:1654", "WorkingDir": "/app", "Entrypoint": ["/usr/bin/dotnet"], "Cmd": ["/app/api/Platform.Api.dll"],
                "ExposedPorts": {"8080/tcp": {}}, "StopSignal": "SIGTERM", "Env": ENV + [f"{key}={value}" for key, value in look.OURS.items() if key != "ASPNETCORE_HTTP_PORTS"],
                "Labels": {"org.opencontainers.image.revision": COMMIT, "org.opencontainers.image.source": look.SOURCE, "org.opencontainers.image.authors": f"A Name, {look.HOME}", "org.opencontainers.image.licenses": "Apache-2.0"},
            },
        }

    def own(self):
        made = [layer(("app/", None))]
        for part, files in self.programs.items():
            made.append(layer(("app/", None), (f"app/{part}/", None), *((f"app/{part}/{name}", data) for name, data in files.items())))
        made.append(layer(("app/", None), ("app/certificates/", None), *((f"app/certificates/{name}", data) for name, data in self.certificates.items())))
        made.append(layer(("app/", None), ("app/licenses/", None), *((f"app/licenses/{name}", data) for name, data in self.licences.items())))
        return made + self.more

    def write(self, change=None, rename=None, spoil=None, settings=lambda data: data):
        layers = self.below + self.own()
        config = copy.deepcopy(self.config)
        config["rootfs"] = {"type": "layers", "diff_ids": [fingerprint(one) for one in layers]}
        data = settings(json.dumps(config).encode())
        names = [f"blobs/sha256/{fingerprint(one)[7:]}" for one in layers]
        images = [{"Config": f"blobs/sha256/{fingerprint(data)[7:]}", "RepoTags": [look.TAG], "Layers": names}]
        if change:
            change(images)
        with tarfile.open(self.path, "w") as tar:
            for name, content in [("manifest.json", json.dumps(images).encode()), (rename or images[0]["Config"], data), *zip(names, layers)]:
                if spoil == name or (spoil == "layer" and name == names[-1]):
                    content = layer(("app/", None), ("app/api/", None), ("app/api/other.dll", text("other")))
                one = tarfile.TarInfo(name)
                one.size = len(content)
                tar.addfile(one, io.BytesIO(content))

    def look(self, **how):
        self.write(**how)
        return look.look(self.path, COMMIT, self.base, getattr(self, "locks", LOCKS))

    def refused(self, words, **how):
        with self.assertRaises(look.Refused) as caught:
            self.look(**how)
        self.assertIn(words, str(caught.exception))

    # What is right

    def test_a_right_image_passes(self):
        image, files = self.look()
        # 10 files of the API, 9 of the worker, 8 of the receiver for AWS, the certificate, LICENSE, NOTICE and three licences.
        self.assertEqual(len(files), 47)
        self.assertRegex(image.id, "^sha256:[0-9a-f]{64}$")

    def test_the_roots_of_azure_s_database_come_with_the_base(self):
        right = list(self.below)
        for keep, words in ((lambda name: False, "has no /etc/ssl/certs/ca-certificates.crt"), (lambda name: "Microsoft" not in name, "Microsoft RSA Root Certificate Authority 2017")):
            with self.subTest(words=words):
                bundle = b"".join(b"-----BEGIN CERTIFICATE-----\n" + base64.encodebytes(data) + b"-----END CERTIFICATE-----\n" for name, data in self.roots.items() if keep(name))
                members = [("etc/", None), ("etc/ssl/", None), ("etc/ssl/certs/", None)] + ([("etc/ssl/certs/ca-certificates.crt", bundle)] if bundle else [])
                self.below = [right[0], layer(*members)]
                self.base["rootfs"]["diff_ids"] = [fingerprint(one) for one in self.below]
                self.refused(words)
        self.below = right
        self.base["rootfs"]["diff_ids"] = [fingerprint(one) for one in self.below]

    def test_the_receiver_for_aws_runs_on_lambda_s_net_and_holds_nothing_of_the_database(self):
        for frameworks in (("Microsoft.NETCore.App", "Microsoft.AspNetCore.App"), ("Microsoft.AspNetCore.App",)):
            with self.subTest(frameworks=frameworks):
                self.programs["lambda"] = fresh("lambda", frameworks=frameworks)
                self.refused("lambda wants another runtime")
        self.programs["lambda"] = fresh("lambda", database=True)
        self.refused("lambda holds what it must not need")

    def test_the_receiver_for_google_brings_no_package_and_nothing_of_the_database_or_of_aws(self):
        self.look()
        for how, words in ((dict(database=True, packages={}), "google holds what it must not need"), (dict(packages={("Newtonsoft.Json", "13.0.3"): HASH}), "The packages of google are not the locked ones"), (dict(packages={("AWSSDK.Core", "4.1.1.3"): HASH}), "google holds what it must not need"),
                           (dict(frameworks=("Microsoft.NETCore.App",)), "google wants another runtime")):
            with self.subTest(how=how):
                self.programs["google"] = fresh("google", **how)
                self.refused(words)
        self.programs["google"] = fresh("google")
        self.programs["google"]["Platform.Lambda.dll"] = text() + STAMP
        self.refused("google holds what it must not need")
        self.programs["google"] = fresh("google")
        for name in ("Amazon.Lambda.Core.dll", "AWSSDK.DynamoDBv2.dll", "more/Platform.Core.dll", "Platform.Google"):
            with self.subTest(name=name):
                self.programs["google"][name] = text() + STAMP
                self.refused(f"google holds files that it must not: ['app/google/{name}']")
                self.programs["google"] = fresh("google")
        self.programs["lambda"]["Platform.Google.dll"] = text() + STAMP
        self.refused("lambda holds what it must not need")

    def test_the_receiver_for_aws_holds_what_lambda_s_runtime_loads(self):
        # Lambda's own program needs Amazon.Lambda.Core from the function's folder. Without it each start ends with 502.
        right = self.programs["lambda"]
        deps = json.loads(right["Platform.Lambda.deps.json"])
        without_target = {**deps, "targets": {name: {key: value for key, value in target.items() if not key.startswith("Amazon.Lambda.Core/")} for name, target in deps["targets"].items()}}
        for words, programs in (("without the file", {key: value for key, value in right.items() if key != "Amazon.Lambda.Core.dll"}),
                                ("not named by deps.json", right | {"Platform.Lambda.deps.json": json.dumps(without_target).encode()}),
                                ("no targets at all", right | {"Platform.Lambda.deps.json": json.dumps({"libraries": deps["libraries"]}).encode()})):
            with self.subTest(words):
                self.programs["lambda"] = programs
                self.refused("lambda lacks Amazon.Lambda.Core, which Lambda's runtime loads from it")
        # As a lock file without it would have it: the package is gone from the lock, the deps.json and the folder alike.
        self.programs["lambda"] = fresh("lambda", packages={("AWSSDK.Core", "4.1.1.3"): HASH})
        self.programs["healer"] = fresh("healer", packages={("AWSSDK.Core", "4.1.1.3"): HASH})
        self.locks = {**LOCKS, "lambda": {("AWSSDK.Core", "4.1.1.3"): HASH}, "healer": {("AWSSDK.Core", "4.1.1.3"): HASH}}
        self.licences.pop("amazon.lambda.core.txt")
        self.refused("lambda lacks Amazon.Lambda.Core")

    def test_the_healer_holds_nothing_of_a_receiver_and_what_lambda_loads(self):
        self.look()
        for name in ("Platform.Core.dll", "Platform.Receiving.dll", "Platform.Lambda.dll", "Platform.Google.dll", "Platform.Data.dll", "Npgsql.dll"):
            with self.subTest(name=name):
                self.programs["healer"][name] = text("order.placed") + STAMP
                self.refused("healer holds what it must not need")
                self.programs["healer"] = fresh("healer")
        for name in ("Platform.Core.pdb", "Platform.Receiving.pdb", "Platform.Other.dll", "more/Platform.Healer.dll"):
            with self.subTest(name=name):
                self.programs["healer"][name] = symbols()
                self.refused("healer holds files that it must not")
                self.programs["healer"] = fresh("healer")
        self.programs["healer"] = fresh("healer", frameworks=("Microsoft.NETCore.App", "Microsoft.AspNetCore.App"))
        self.refused("healer wants another runtime")
        self.programs["healer"] = fresh("healer")
        del self.programs["healer"]["Amazon.Lambda.Core.dll"]
        self.refused("healer lacks Amazon.Lambda.Core, which Lambda's runtime loads from it")

    def test_the_known_roots_are_those_of_azure(self):
        self.assertEqual(set(look.ROOTS), {"DigiCert Global Root G2", "Microsoft RSA Root Certificate Authority 2017"})

    def test_compressed_layers_pass_too(self):
        import gzip
        plain = self.own

        def packed():
            return plain()

        self.write()
        # The newer store of Docker writes layers compressed. The fingerprints are of the plain form.
        layers = self.below + packed()
        with tarfile.open(self.path) as tar:
            images = json.loads(tar.extractfile("manifest.json").read())
            config = tar.extractfile(images[0]["Config"]).read()
        with tarfile.open(self.path, "w") as tar:
            for name, content in [("manifest.json", json.dumps(images).encode()), (images[0]["Config"], config), *zip(images[0]["Layers"], map(gzip.compress, layers))]:
                one = tarfile.TarInfo(name)
                one.size = len(content)
                tar.addfile(one, io.BytesIO(content))
        look.look(self.path, COMMIT, self.base, LOCKS)

    # The file

    def test_two_images(self):
        self.refused("exactly the one image", change=lambda images: images.append(images[0]))

    def test_another_tag(self):
        self.refused("exactly the one image", change=lambda images: images[0].update(RepoTags=["ghcr.io/oplf-svg/webhook-platform:latest"]))

    def test_one_more_tag(self):
        self.refused("exactly the one image", change=lambda images: images[0]["RepoTags"].append("postgres:18.7"))

    def test_settings_of_another_name(self):
        wrong = "blobs/sha256/" + "0" * 64
        self.refused("not the ones that the file names", change=lambda images: images[0].update(Config=wrong), rename=wrong)

    def test_a_layer_left_out(self):
        self.refused("A layer is missing", change=lambda images: images[0]["Layers"].pop())

    def test_a_layer_that_is_another_one(self):
        self.refused("is not the one that the settings name", spoil="layer")

    # The settings

    def test_settings(self):
        mistakes = [
            ("User", "root"), ("User", ""), ("User", "1654"), ("User", "0:0"), ("WorkingDir", "/"), ("Entrypoint", ["/bin/sh", "-c"]), ("Entrypoint", None),
            ("Cmd", ["/app/worker/Platform.Worker.dll"]), ("ExposedPorts", {"8080/tcp": {}, "22/tcp": {}}), ("ExposedPorts", None), ("StopSignal", "SIGKILL"), ("StopSignal", None),
            ("Volumes", {"/app": {}}), ("Healthcheck", {"Test": ["CMD", "x"]}), ("OnBuild", ["RUN x"]),
        ]
        for name, value in mistakes:
            with self.subTest(name=name, value=value):
                right = copy.deepcopy(self.config)
                self.config["config"][name] = value
                self.refused(name)
                self.config = right

    def test_a_setting_that_is_refused_is_not_printed(self):
        self.config["config"]["User"] = "somebody"
        with self.assertRaises(look.Refused) as caught:
            self.look()
        self.assertEqual(str(caught.exception), "User is not '1654:1654'.")

    def test_environment(self):
        for change in (lambda env: env.append("PLATFORM_DATABASE=Password=x"), lambda env: env.remove("DOTNET_EnableDiagnostics=0"), lambda env: env.__setitem__(0, "PATH=/app"), lambda env: env.append("DOTNET_STARTUP_HOOKS=/app/x.dll")):
            with self.subTest():
                right = copy.deepcopy(self.config)
                change(self.config["config"]["Env"])
                self.refused("not those of the base and ours")
                self.config = right

    def test_labels(self):
        for name, value, words in (("revision", "b" * 40, "this commit"), ("revision", "unknown", "this commit"), ("source", "https://github.com/somebody/else", "this repo"), ("licenses", "MIT", "another licence"),
                                   ("licenses", "", "another licence"), ("authors", f"Another Name, {look.HOME}", "somebody else"), ("authors", "A Name", "somebody else"), ("authors", "", "somebody else")):
            with self.subTest(name):
                right = copy.deepcopy(self.config)
                self.config["config"]["Labels"][f"org.opencontainers.image.{name}"] = value
                self.refused(words)
                self.config = right

    def test_another_machine(self):
        self.config["architecture"] = "arm64"
        self.refused("another kind of machine")

    # The layers and the files

    def test_another_base(self):
        self.base["rootfs"]["diff_ids"][1] = "sha256:" + "1" * 64
        self.refused("does not stand on the base")

    def test_a_base_with_more(self):
        self.base["rootfs"]["diff_ids"].append("sha256:" + "1" * 64)
        self.refused("does not stand on the base")

    def test_too_many_layers(self):
        self.more = [layer(("app/", None))]
        self.refused("another number of layers")

    def test_nothing_of_ours(self):
        self.own = lambda: []
        self.refused("another number of layers")

    def test_files(self):
        mistakes = [
            (("etc/passwd", b"root"), "outside of /app"), (("app/../etc/passwd", b"root"), "changes what is below"), (("app/.wh.api", b""), "changes what is below"),
            (("app/worker/.wh..wh..opq", b""), "changes what is below"), (("app/worker/link", b"", {"type": tarfile.SYMTYPE, "linkname": "/etc/passwd"}), "not a plain file"),
            (("app/worker/hard", b"", {"type": tarfile.LNKTYPE, "linkname": "app/worker/Npgsql.dll"}), "not a plain file"), (("app/worker/null", b"", {"type": tarfile.CHRTYPE}), "not a plain file"),
            (("app/worker/x", b"x", {"uid": 1654}), "does not belong to root"), (("app/worker/x", b"x", {"gid": 1654}), "does not belong to root"),
            (("app/worker/x", b"x", {"mode": 0o4755}), "could be changed"), (("app/worker/x", b"x", {"mode": 0o666}), "could be changed"), (("app/worker/x", b"x", {"mode": 0o664}), "could be changed"),
            (("app/worker/", None, {"mode": 0o777}), "could be changed"), (("app/worker/x", b"x", {"mode": 0o600}), "cannot be read"), (("app/worker/", None, {"mode": 0o700}), "cannot be read"),
            (("app/worker/sh", b"x"), "tools inside"), (("app/worker/busybox", b"x"), "tools inside"),
            (("app/worker/Platform.Worker", b"\x7fELFx"), "one kind of machine"), (("app/worker/run", b"#!/bin/sh"), "one kind of machine"),
            (("app/other/x.dll", b"x"), "that nobody knows"), (("app/appsettings.json", b"{}"), "that nobody knows"), (("app/api", b"x"), "that nobody knows"), (("app/other/", None), "that nobody knows"),
            (("app/worker/./x", b"x"), "written in another way"), (("app/worker//x", b"x"), "written in another way"), (("app/worker/x/.", None), "written in another way"),
        ]
        plain = self.own
        for member, words in mistakes:
            with self.subTest(member[0], words=words):
                self.own = lambda member=member: [*plain()[:2], layer(*((f"app/worker/{name}", data) for name, data in self.programs["worker"].items()), member), *plain()[3:]]
                self.refused(words)
        self.own = plain

    def test_a_file_that_is_there_twice(self):
        plain = self.own
        first = ("app/api/Platform.Api.dll", text("somebody@example.com"))
        for where in (1, 2):
            with self.subTest(where):
                made = plain()
                again = layer(first, *((f"app/api/{name}", data) for name, data in self.programs["api"].items())) if where == 1 else layer(*((f"app/worker/{name}", data) for name, data in self.programs["worker"].items()), first)
                self.own = lambda: [*made[:where], again, *made[where + 1:]]
                self.refused("app/api/Platform.Api.dll is there twice")
        self.own = plain
        # Docker writes both to the same place, and the second one counts: here the test build.
        for other in ("./Platform.Core.dll", "/Platform.Core.dll"):
            with self.subTest(other):
                self.programs["api"][other] = text("order.placed", "PLATFORM_FAULT") + STAMP
                self.refused(f"app/api/{other} is written in another way")
                self.programs["api"] = fresh("api")

    def test_a_layer_that_goes_on_behind_what_can_be_read(self):
        plain = self.own
        for more in (unreadable("app/api/notes.txt", b"somebody@example.com"), unreadable("app/api/x", b"") + layer(("usr/bin/sh", b"\x7fELF")), b"\0" * 1024 + layer(("usr/bin/sh", b"x")), b"x"):
            with self.subTest(more[:20]):
                made = plain()
                self.own = lambda: [made[0], behind(made[1], more), *made[2:]]
                self.refused("Layer 3 goes on behind what can be read")
        self.own = plain
        # As Go's tar writes it: two empty blocks at the end, and nothing more.
        made = plain()
        self.own = lambda: [made[0], behind(made[1], b""), *made[2:]]
        self.look()
        self.own = plain

    def test_private_in_what_a_layer_says(self):
        plain = self.own
        for member in (("app/worker/somebody@example.com/", None), ("app/worker/x/", None, {"uname": "somebody@example.com"}), ("app/worker/x/", None, {"gname": "somebody@example.com"}), ("app/worker/x/", None, {"pax_headers": {"comment": "somebody@example.com"}}), ("app/worker/x/", None, {"pax_headers": {"somebody@example.com": "x"}})):
            with self.subTest(member):
                self.own = lambda member=member: [*plain()[:2], layer(*((f"app/worker/{name}", data) for name, data in self.programs["worker"].items()), member), *plain()[3:]]
                self.refused("The name of a file holds a mail address")
        self.own = plain

    def test_a_tool_in_the_base(self):
        for member in (("usr/bin/bash", b"x"), ("usr/bin/dpkg", b"x"), ("bin/sh", b"", {"type": tarfile.SYMTYPE, "linkname": "dash"}), ("usr/local/bin/busybox", b"", {"type": tarfile.LNKTYPE, "linkname": "usr/bin/dotnet"})):
            with self.subTest(member[0]):
                self.below[1] = layer(member)
                self.base["rootfs"]["diff_ids"][1] = fingerprint(self.below[1])
                self.refused("tools inside")

    def test_nothing_was_looked_into(self):
        self.below[0] = layer(("usr/", None))
        self.base["rootfs"]["diff_ids"][0] = fingerprint(self.below[0])
        self.refused("not really looked into")

    # The certificates

    def test_certificates(self):
        mistakes = [
            ({}, "not the ones that are known"), ({"aws-rds-eu-west-2.pem": CERTIFICATE + b" "}, "is not the one that is known"), ({"aws-rds-eu-west-2.pem": b""}, "is not the one that is known"),
            ({"aws-rds-eu-west-2.pem": CERTIFICATE, "another.pem": CERTIFICATE}, "not the ones that are known"), ({"another.pem": CERTIFICATE}, "not the ones that are known"),
            ({"aws-rds-eu-west-2.pem": CERTIFICATE + b"and something else"}, "is not the one that is known"),
        ]
        for certificates, words in mistakes:
            with self.subTest(certificates):
                self.certificates = certificates
                self.refused(words)

    def test_the_known_fingerprint_has_the_right_form(self):
        self.doCleanups()
        self.assertTrue(look.CERTIFICATES)
        for path, known in look.CERTIFICATES.items():
            self.assertRegex(path, r"^app/certificates/[a-z0-9-]+\.pem$")
            self.assertRegex(known, r"^sha256:[0-9a-f]{64}$")
            file = look.ROOT / path.removeprefix("app/")
            if file.exists():
                self.assertEqual(fingerprint(file.read_bytes()), known)

    # The licences

    def test_licences(self):
        notice = "webhook-platform\n{}\n"
        mistakes = [
            ({"npgsql.txt": None}, "not those of what is inside"), ({"LICENSE": None}, "not those of what is inside"), ({"NOTICE": None}, "not those of what is inside"), ({"other.txt": b"x" * 300}, "not those of what is inside"),
            ({"LICENSE": LICENCE + b" "}, "letter by letter"), ({"npgsql.txt": b"short"}, "too short"),
            ({"NOTICE": notice.format("Copyright 2026 OWNER_NAME").encode()}, "not filled in"), ({"NOTICE": notice.format("").encode()}, "whose it is"), ({"NOTICE": notice.format("Copyright 2026 ").encode()}, "whose it is"),
            ({"NOTICE": notice.format("Copyright A Name").encode()}, "whose it is"), ({"NOTICE": notice.format("Copyright 2026 A Name\nCopyright 2026 Another").encode()}, "whose it is"),
            ({"NOTICE": notice.format("Copyright 2026 Another Name").encode()}, "somebody else"), ({"NOTICE": notice.format("Copyright 2026 " + "x" * 80).encode()}, "whose it is"),
        ]
        for change, words in mistakes:
            with self.subTest(change):
                right = dict(self.licences)
                self.licences = {name: data for name, data in (self.licences | change).items() if data is not None}
                self.refused(words)
                self.licences = right

    def test_a_new_package_needs_its_licence(self):
        other = {("Npgsql", "10.0.3"): HASH, ("Another.Package", "1.0.0"): HASH}
        self.write()
        with self.assertRaisesRegex(look.Refused, "another.package.txt"):
            look.look(self.path, COMMIT, self.base, {part: other for part in look.PROGRAMS})

    def test_the_licence_of_the_repo(self):
        self.doCleanups()
        file = look.ROOT / "LICENSE"
        if file.exists():
            self.assertEqual(fingerprint(file.read_bytes()), look.APACHE)

    # The programs

    def test_programs(self):
        other = {("Npgsql", "10.0.3"): HASH, ("Newtonsoft.Json", "13.0.3"): HASH}
        mistakes = [
            (dict(core=("order.placed", "PLATFORM_FAULT")), "of the test build"), (dict(data=("select pg_advisory_xact_lock", "PLATFORM_SQL")), "of the test build"),
            (dict(core=()), "not really looked into"), (dict(data=()), "not really looked into"), (dict(packages=other), "not the locked ones"),
            (dict(packages={("Npgsql", "10.0.2"): HASH}), "not the locked ones"), (dict(packages={("Npgsql", "10.0.3"): "sha512-other"}), "not the locked ones"),
            (dict(frameworks=("Microsoft.NETCore.App",)), "another runtime"), (dict(version="11.0.0"), "another runtime"),
        ]
        for part in look.PROGRAMS:
            for how, words in mistakes:
                # The receiver for AWS has no part of the database, runs on .NET alone, and its package is another. So has the healer,
                # which has nothing of the core either.
                if part == "healer" and "core" in how:
                    continue
                if part in ("lambda", "healer") and ("data" in how or how.get("frameworks") == ("Microsoft.NETCore.App",)):
                    continue
                # Nor has the receiver for Google.
                if part == "google" and "data" in how:
                    continue
                if part in ("lambda", "healer") and "packages" in how:
                    how = {"packages": {("AWSSDK.Core", "4.1.1.3") if key == ("Npgsql", "10.0.3") else key: value for key, value in how["packages"].items()}}
                with self.subTest(part=part, how=how):
                    self.programs[part] = fresh(part, **how)
                    self.refused(words)
                    self.programs[part] = fresh(part)

    def test_a_program_that_is_not_complete(self):
        for part, name in look.PROGRAMS.items():
            for end in (".dll", ".deps.json", ".runtimeconfig.json"):
                with self.subTest(part=part, end=end):
                    del self.programs[part][name + end]
                    self.refused("is not complete")
                    self.programs[part] = fresh(part)

    def test_a_program_of_another_commit(self):
        other = b"1.0.0+" + b"b" * 40
        for part, name in look.PROGRAMS.items():
            for dll in (f"{name}.dll", *(f"{one}.dll" for one in SHARED[part])):
                for stamp in (other, b"", STAMP[:-1], COMMIT.encode()):
                    with self.subTest(part=part, dll=dll, stamp=stamp):
                        self.programs[part][dll] = self.programs[part][dll].replace(STAMP, stamp)
                        self.refused(f"{dll} of {part} was not made from this commit")
                        self.programs[part] = fresh(part)

    def test_one_more_program_of_another_commit(self):
        more = ("Platform.Other.dll", "Platform.Receiving.dll", "more/Platform.Other.dll", "npgsql.dll", "Npgsql.Other.dll", "es/Platform.Other.resources.dll")
        # The receiver for Google has a list of its files, and this one is on it.
        for part, names in (("api", more), ("worker", more), ("lambda", more), ("google", ("Platform.Receiving.dll",))):
            for name in names:
                for stamp in (b"1.0.0+" + b"b" * 40, b"", COMMIT.encode()):
                    with self.subTest(part=part, name=name, stamp=stamp):
                        self.programs[part][name] = text("x") + stamp
                        self.refused(f"app/{part}/{name} was not made from this commit")
                        self.programs[part][name] = text("x") + STAMP
                        self.look()
                        self.programs[part] = fresh(part)

    def test_what_is_packed_and_cannot_be_read(self):
        source = b"[assembly: Version(" + STAMP + b")]"
        size, pack = len(source), packed(source)[4:]
        wrong = {
            "another commit": symbols(b"1.0.0+" + b"b" * 40), "no commit": symbols(b""), "only the number": symbols(COMMIT.encode()), "before the plus": symbols(COMMIT.encode() + b"+"), "not packed": b"BSJB" + source, "nothing": b"",
            "cut off": b"BSJB" + packed(source)[:-20], "packed in another way": b"BSJB" + size.to_bytes(4, "little") + zlib.compress(source),
            "a length too much": b"BSJB" + (size + 1).to_bytes(4, "little") + pack, "a length too little": b"BSJB" + (size - 1).to_bytes(4, "little") + pack,
        }
        for part, name in look.PROGRAMS.items():
            for pdb in (f"{name}.pdb", *(f"{one}.pdb" for one in SHARED[part])):
                for what, data in wrong.items():
                    with self.subTest(part=part, pdb=pdb, what=what):
                        self.programs[part][pdb] = data
                        self.refused(f"What is packed into app/{part}/{pdb} was not really looked into")
                        self.programs[part] = fresh(part)

    # What must not be public

    def test_private(self):
        mistakes = {
            "the folder of a person": (f"/Users/{PERSON}/code", f"/home/{PERSON}/code", "/home/runner2/x", "/home/application/x", f"/home/ñ{PERSON}", f"/Users/Ñ{PERSON}", f"C:\\Users\\{PERSON}", f"C:\\\\Users\\\\{PERSON}", f"c:\\users\\{PERSON}", f"d:\\\\Users\\\\{PERSON}"),
            "a mail address": ("somebody@example.com", "<some.body+x@mail.Example.co>", "x" * 99 + "@example.com", "'some body'@example.com", "a@b-c.com-d", "A.PERSON@EXAMPLE.COM", "a@b.c.d.e.f.com", *(f"a@b.{end}" for end in "com org net edu gov io dev app ai me info co eu uk ie es cat gal fr de at ch it nl be pt pl se no dk us ca mx ar cl pe br local".split()), "a@B.DE", "A@B-2.C_D.IO"),
            "a key": ("-----BEGIN PRIVATE KEY-----", "-----BEGIN RSA PRIVATE KEY-----", *(f"gh{kind}_" + "a1B" * 12 for kind in "opsur"), "github_pat_" + "a1B" * 8, "AKIA" + "A1" * 8, "ASIA" + "A1" * 8, "AccountKey=" + "aB1/" * 5, "SharedAccessKey=" + "aB1/" * 5, "?sv=1&sig=" + "aB1%2F" * 4, "?sig=" + "aB1/" * 5, "sk_live_" + "a1" * 8, "rk_live_" + "a1" * 8, "npm_" + "a1B" * 10, "xoxb-" + "1" * 10, "AIza" + "a1B" * 10, "sk-ant-" + "a1B-" * 5, "whsec_" + "aB1/" * 8, "eyJ" + "a" * 20 + ".eyJ" + "b" * 20, "AWS_SECRET_ACCESS_KEY=" + "aB1/" * 10, '"aws_secret_access_key": "' + "aB1+" * 10),
            "a password": ("Password=hunter2", "password = hunter2", "Pwd=abc", "PASSWORD   =   abc", '"Password": "x"', "\"pwd\":\"x\"", '"password"   :   "x"', "postgres://user:pw@db", "https://a.b%20c:xyz@host", "amqp://u:p?:+=~@h", "amqp://u:p@h",
                           "Host=db;Password='hunter2'", 'Host=db;Password="hunter2"', "Pwd = 'abc'", "redis://:hunter2@cache:6379", '"DbPassword": "x"', '"db_pwd":"x"'),
            "the number of an account": ("arn:aws:iam::123456789012:role/x", "/subscriptions/0f8fad5b-d9cb-469f-a165-70867728950e/x", "x0F8FAD5B-D9CB-469F-A165-70867728950Ex"),
        }
        self.assertEqual(set(mistakes), set(look.PRIVATE))
        for what, words in mistakes.items():
            for word in words:
                # In both forms of text, the second one at both places where it can begin, and packed: once, and in a packed .pdb.
                wide = word.encode("utf-16-le")
                for form in (word.encode(), b"\0" + wide, b"\0\0" + wide, packed(word.encode()), packed(b"\0" + wide), packed(symbols(more=packed(word.encode())))):
                    for name in ("Platform.Data.dll", "Platform.Data.pdb", "Platform.Api.staticwebassets.endpoints.json"):
                        with self.subTest(what=what, word=word, name=name):
                            right = dict(self.programs["api"])
                            self.programs["api"][name] = right.get(name, b"") + form
                            self.refused(f"app/api/{name} holds {what}")
                            self.programs["api"] = right

    def test_private_in_json_that_writes_a_letter_as_its_number(self):
        for body, what in ((b'{"x": "somebody\\u0040example.com"}', "a mail address"), (b'{"x": "\\/Users\\/' + PERSON.encode() + b'\\/x"}', "the folder of a person")):
            with self.subTest(body):
                self.programs["api"]["Platform.Api.staticwebassets.endpoints.json"] = body
                self.refused(f"app/api/Platform.Api.staticwebassets.endpoints.json holds {what}")

    def test_private_in_a_long_text_that_is_packed(self):
        self.programs["api"]["Platform.Data.pdb"] = symbols(more=packed(b" " * 70_000 + b"somebody@example.com"))
        self.refused("app/api/Platform.Data.pdb holds a mail address")

    def test_private_between_bytes_that_are_no_text(self):
        # A byte above 127 is no letter here. Otherwise it could hide what stands beside it.
        self.programs["api"]["Platform.Data.dll"] += b"\xe9123456789012\xe9"
        self.refused("holds the number of an account")

    def test_private_in_a_licence_and_in_the_settings(self):
        right = dict(self.licences)
        self.licences["NOTICE"] += b"somebody@example.com"
        self.refused("app/licenses/NOTICE holds a mail address")
        self.licences = right
        for path in (f"/Users/{PERSON}/x", f"C:\\Users\\{PERSON}\\x"):
            with self.subTest(path):
                self.config["history"] = [{"created_by": f"COPY {path} /app"}]
                self.refused("The text of the settings holds the folder of a person")
        self.config["history"] = []
        self.config["config"]["Labels"]["org.opencontainers.image.vendor"] = "somebody@example.com"
        self.refused("The text of the settings holds a mail address")
        del self.config["config"]["Labels"]["org.opencontainers.image.vendor"]
        # A key that is there twice, of which only the last counts, and a letter that is written as its number.
        self.refused("The text of the settings holds a mail address", settings=lambda data: data.replace(b'{"os"', b'{"os": "somebody@example.com", "os"', 1))
        self.refused("The text of the settings holds a mail address", settings=lambda data: data.replace(b'{"os"', b'{"x": "somebody\\u0040example.com", "os"', 1))

    def test_private_in_a_package_of_somebody_else(self):
        # Not refused: it is public already.
        for part in look.PROGRAMS.keys() - look.PACKAGELESS:
            self.programs[part]["AWSSDK.Core.dll" if part in ("lambda", "healer") else "Npgsql.dll"] += b"somebody@example.com /home/somebody/x 0f8fad5b-d9cb-469f-a165-70867728950e"
        self.licences["npgsql.txt"] += b" somebody@example.com"
        self.licences["awssdk.core.txt"] += b" somebody@example.com"
        self.look()
        # But only what a locked package is called, and only in its place.
        for part, name in (("api", "Other.dll"), ("worker", "npgsql.dll"), ("api", "Npgsql.pdb"), ("worker", "Npgsql.Other.dll"), ("worker", "more/Npgsql.dll")):
            with self.subTest(part=part, name=name):
                right = dict(self.programs[part])
                self.programs[part][name] = (text() + STAMP if name.endswith(".dll") else symbols()) + b"somebody@example.com"
                self.refused(f"app/{part}/{name} holds a mail address")
                self.programs[part] = right

    def deps(self, part, change):
        file = f"{look.PROGRAMS[part]}.deps.json"
        deps = json.loads(self.programs[part][file])
        change(deps, next(iter(deps["targets"].values())))
        self.programs[part][file] = json.dumps(deps).encode()

    def test_a_package_that_the_lock_file_alone_has_moved_on(self):
        # Another version, other bytes, a DLL that is not called like its package, one in a folder of a language, one for one
        # kind of machine, and a package that brings none: the lock file and what the build makes of it, and no line anywhere else.
        new = "sha512-" + "y" * 86 + "=="
        self.locks = {**LOCKS, "api": {("Npgsql", "10.0.4"): new, ("Nothing.Inside", "1.0.0"): new}}
        self.programs["api"] = fresh("api", packages=self.locks["api"])
        del self.programs["api"]["Nothing.Inside.dll"]

        def change(deps, target):
            target["Nothing.Inside/1.0.0"] = {}
            target["Npgsql/10.0.4"] = {"runtime": {"lib/net10.0/Npgsql.dll": {}, "lib/net10.0/Other.Name.dll": {}},
                                       "resources": {"lib/net10.0/de/Npgsql.resources.dll": {"locale": "de"}},
                                       "runtimeTargets": {"runtimes/win/lib/net10.0/Npgsql.Windows.dll": {}}}

        self.deps("api", change)
        for name in ("Npgsql.dll", "Other.Name.dll", "de/Npgsql.resources.dll", "runtimes/win/lib/net10.0/Npgsql.Windows.dll"):
            self.programs["api"][name] = text("new")
        self.licences["nothing.inside.txt"] = b"Nothing " * 50
        self.look()

    def test_what_a_program_says_is_a_package_s(self):
        # Ours stays ours, whatever deps.json says of it.
        self.deps("api", lambda deps, target: target["Npgsql/10.0.3"]["runtime"].update({"lib/net10.0/Platform.Other.dll": {}}))
        self.programs["api"]["Platform.Other.dll"] = text("x")
        self.refused("app/api/Platform.Other.dll was not made from this commit")
        self.programs["api"] = fresh("api")
        # And only what a package names is a package's, not what a project of ours names.
        self.deps("api", lambda deps, target: target["Platform.Api/1.0.0"]["runtime"].update({"Other.dll": {}}))
        self.programs["api"]["Other.dll"] = text("x")
        self.refused("app/api/Other.dll was not made from this commit")

    def test_a_kind_that_nobody_looks_into(self):
        for part in look.PROGRAMS:
            for name in ("wwwroot/site.js.gz", "data.zip", "Npgsql", "Platform.dll.br", "more/x.resources"):
                with self.subTest(part=part, name=name):
                    right = dict(self.programs[part])
                    self.programs[part][name] = b"x"
                    # A part with a list of its files refuses any other file before its kind is looked at.
                    self.refused(f"{part} holds files that it must not" if part in look.ONLY else f"app/{part}/{name} is of a kind that nobody looks into")
                    self.programs[part] = right
            if part in look.ONLY:
                continue
            # Also by how it begins, not only by its name.
            for name, data in (("x.dll", b"PK" + STAMP), ("x.pdb", b"MZ" + symbols()), ("x.json", b"\x1f\x8b"), ("x.json", b""), ("x.json", b" {}"), ("x.dll.br", b"MZ"), ("x.json.gz", b"{")):
                with self.subTest(part=part, name=name, data=data):
                    right = dict(self.programs[part])
                    self.programs[part][name] = data
                    self.refused(f"app/{part}/{name} is of a kind that nobody looks into")
                    self.programs[part] = right

    def test_what_was_found_is_not_printed(self):
        for name, data, words in (("Platform.Data.pdb", symbols(more=b"somebody@example.com"), "app/api/Platform.Data.pdb holds a mail address."), ("somebody@example.com", b"somebody@example.com", "The name of a file holds a mail address.")):
            with self.subTest(name):
                right = dict(self.programs["api"])
                self.programs["api"][name] = data
                with self.assertRaises(look.Refused) as caught:
                    self.look()
                self.assertEqual(str(caught.exception), words)
                self.programs["api"] = right

    def test_what_is_not_private(self):
        for word in ("/home/runner/work/webhook-platform/webhook-platform/src/Platform.Api/obj/Platform.Api.pdb", "COPY /rootfs/home/app /home/app", "https://raw.githubusercontent.com/oplf-svg/webhook-platform/" + COMMIT + "/*",
                     "@GSystem.Net.Primitives.dll", "@System.IO.Compression.dll", "@System.IO", "@Microsoft.AI.dll", "x@System.Net", "x@system.network", "Password", "Password=", "password=;Host=x", "Password={secret}", "Password='x'", "pwd=\"x\"", "Password=<x>", "Password='{0}'", 'Password="{password}"', "redis://:{password}@cache", '"DbPassword": ""', '"DbPassword": "{x}"', "aws_secret_access_key=short", '"Password": ""', '"password": "{secret}"', "postgres://db:5432/x", "https://example.com:8080/x@y", "http://{host}:{port}@x", "http://a:{port}@x", "x@y.id", "@this.Is.It(", "users:\\x", "?sig=short", "AccountKey=short", "npm_x", "xoxb-1", "AKIA" + "A1" * 7 + "A", "whsec_", COMMIT.replace("a", "1"), "sha256:" + "1" * 64, "20261125004917", "12345678901", "a1234-b1234", "org.opencontainers.image.source"):
            with self.subTest(word):
                right = dict(self.programs["api"])
                self.programs["api"]["Platform.Data.pdb"] = symbols(more=word.encode() + b"\0\0\0" + word.encode("utf-16-le") + b"\0\0\0" + packed(word.encode()))
                self.look()
                self.programs["api"] = right

    def test_a_name_in_a_pdb_behind_a_byte_that_is_an_at(self):
        # As in our .pdb files: the byte before a name of the references can be any byte, also "@".
        self.programs["api"]["Platform.Data.pdb"] = symbols(more=b"\x00\x00\x01\x40System.IO.Compression.dll\x00\x01\x00\x40System.IO.Pipelines.dll\x00")
        self.look()

    # What it says

    def main(self):
        for name, value in (("base_config", lambda dockerfile: self.base), ("locked", lambda: LOCKS)):
            self.addCleanup(setattr, look, name, getattr(look, name))
            setattr(look, name, value)
        out, log = io.StringIO(), io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(log):
            done = look.main([str(self.path), COMMIT])
        return done, out.getvalue(), log.getvalue().splitlines()

    def test_the_two_lines_for_the_next_job_and_the_rest_for_the_log(self):
        image, files = self.look()
        done, out, log = self.main()
        self.assertEqual((done, out), (0, f"tar={hashlib.sha256(self.path.read_bytes()).hexdigest()}\nconfig={image.id}\n"))
        self.assertEqual(len(log), len(files) + 2)
        self.assertIn("The base holds the roots of Azure's database: DigiCert Global Root G2, Microsoft RSA Root Certificate Authority 2017.", log)
        self.assertIn(f"{fingerprint(LICENCE)}       280 app/licenses/LICENSE", log)

    def test_nothing_for_the_next_job_if_it_is_refused(self):
        self.programs["api"]["Platform.Data.pdb"] = symbols(more=b"somebody@example.com")
        self.write()
        self.assertEqual(self.main(), (1, "", ["Refused: app/api/Platform.Data.pdb holds a mail address."]))

    def test_a_refusal_that_would_show_it(self):
        # Refused for another reason, and the name of the file would stand in the log.
        # Docker writes a name without a slash in front.
        for name in ("etc/somebody@example.com", f"Users/{PERSON}/x", f"/Users/{PERSON}/x", f"home/{PERSON}/.ssh/id_rsa", f"app/licenses/home/{PERSON}/x", f"app/certificates/home/{PERSON}/x"):
            with self.subTest(name):
                self.more = []
                plain = self.own
                self.own = lambda name=name: [*plain()[:-1], layer((name, b"x"))]
                self.write()
                self.own = plain
                self.assertEqual(self.main(), (1, "", ["Refused: something that looks private, so it is not said here."]))

    def test_a_name_without_a_slash_in_front(self):
        for words in (f"Users/{PERSON}/x is outside of /app.", f"The licences are not those of what is inside: ['home/{PERSON}/x'].", f"etc/{PERSON}@example.com"):
            self.assertTrue(look.looks_private(words), words)
        self.assertFalse(look.looks_private("app/api/Platform.Api.dll was not made from this commit."))

    def test_what_a_program_says_of_its_packages_is_not_printed(self):
        libraries = {"Platform.Api/1.0.0": {"type": "project", "sha512": ""}, "Npgsql/10.0.3": {"type": "package", "sha512": HASH}, f"{PERSON} at 1 High Street/1.0.0": {"type": "package", "sha512": "x"}}
        self.programs["api"]["Platform.Api.deps.json"] = json.dumps({"libraries": libraries}).encode()
        self.write()
        self.assertEqual(self.main(), (1, "", ["Refused: The packages of api are not the locked ones: 1 other, and of the locked ones [] are missing."]))

    def test_what_cannot_be_read_says_nothing_of_it(self):
        # The file names settings that are not in it, under a name that would show something.
        self.write(change=lambda images: images[0].__setitem__("Config", f"blobs/{PERSON}@example.com"), rename="blobs/other")
        self.assertEqual(self.main(), (1, "", ["Refused: something could not be read (KeyError)."]))


class Base(unittest.TestCase):
    def setUp(self):
        self.config = json.dumps({"os": "linux", "architecture": "amd64", "config": {"Env": ENV}, "rootfs": {"diff_ids": []}}).encode()
        self.manifest = json.dumps({"config": {"digest": fingerprint(self.config)}}).encode()
        self.platforms = [("linux", "amd64", self.manifest), ("linux", "arm64", b"{}")]
        self.build()

    def build(self):
        self.index = json.dumps({"manifests": [{"digest": fingerprint(data), "platform": {"os": os, "architecture": kind}} for os, kind, data in self.platforms]}).encode()
        self.there = {fingerprint(one): one for one in (self.config, self.manifest, self.index)}
        self.file = f"# a word\nFROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble-chiseled@{fingerprint(self.index)}\nWORKDIR /app\nCOPY api/ api/\nENV A=1 \\\n    B=2\nCMD [\"x\"]\n"

    def read(self, text=None):
        asked = []

        def fetch(address):
            asked.append(address)
            return self.there[address.rpartition("/")[2]]

        config = look.base_config(text or self.file, fetch)
        self.assertTrue(all(address.startswith("https://mcr.microsoft.com/v2/dotnet/aspnet/") for address in asked))
        return config

    def test_right(self):
        self.assertEqual(self.read()["config"]["Env"], ENV)

    def test_the_real_dockerfile_has_the_right_form(self):
        file = look.ROOT / "Dockerfile"
        with self.assertRaises(KeyError):
            self.read(file.read_text())

    def test_other_bases(self):
        for old, new in (("@" + fingerprint(self.index), ""), ("mcr.microsoft.com", "mcr.example.com"), ("dotnet/aspnet", "dotnet/sdk"), ("-noble-chiseled", "-noble"), ("10.0.15", "10.0"), ("FROM ", "FROM --platform=linux/arm64 ")):
            with self.subTest(old), self.assertRaisesRegex(look.Refused, "does not start from"):
                self.read(self.file.replace(old, new))

    def test_more_than_copying(self):
        for line in ("RUN echo x", "ADD https://example.com/x /x", "FROM scratch AS other\nRUN x", "VOLUME /x", "HEALTHCHECK NONE", "ONBUILD RUN x", "SHELL [\"x\"]", "ARG X"):
            with self.subTest(line), self.assertRaisesRegex(look.Refused, "does more than copy"):
                self.read(self.file + line + "\n")

    def test_another_reader(self):
        for line in ("# syntax=docker/dockerfile:1", "#syntax = x", "# escape=`", "# check=skip=all"):
            with self.subTest(line), self.assertRaisesRegex(look.Refused, "another reader"):
                self.read(line + "\n" + self.file)

    def test_the_registry_gives_something_else(self):
        for one in list(self.there):
            with self.subTest(one):
                right = self.there[one]
                self.there[one] = right + b" "
                with self.assertRaisesRegex(look.Refused, "gave something else"):
                    self.read()
                self.there[one] = right

    def test_not_for_this_machine(self):
        for platforms in ([("linux", "arm64", self.manifest)], [("linux", "amd64", self.manifest)] * 2, [("windows", "amd64", self.manifest)]):
            self.platforms = platforms
            self.build()
            with self.subTest(platforms=len(platforms)), self.assertRaisesRegex(look.Refused, "not there for this kind"):
                self.read()

    def test_another_version_inside(self):
        with self.assertRaisesRegex(look.Refused, "another version"):
            self.read(self.file.replace("10.0.15", "10.0.16"))


class Contents(unittest.TestCase):
    def setUp(self):
        self.names = [f"pkg:deb/ubuntu/{one.replace('+', '%2B')}@1?arch=amd64" for one in look.BASE_PACKAGES] + ["pkg:deb/ubuntu/openssl@3?arch=amd64", "pkg:nuget/Amazon.Lambda.Core@3.4.0", "pkg:nuget/AWSSDK.Core@4.1.1.3", "pkg:nuget/Npgsql@10.0.3", "pkg:nuget/Microsoft.NETCore.App.Runtime.linux-x64@10.0.15"]

    def check(self):
        return look.check_contents({"spdxVersion": "SPDX-2.3", "packages": [{"externalRefs": [{"referenceType": "purl", "referenceLocator": one}]} for one in self.names] + [{"name": "without"}]}, LOCKS)

    def test_right(self):
        self.assertEqual(self.check(), (len(look.BASE_PACKAGES) + 1, 4))

    def test_what_is_missing(self):
        for number in [*range(len(look.BASE_PACKAGES)), len(look.BASE_PACKAGES) + 1, len(look.BASE_PACKAGES) + 2, len(look.BASE_PACKAGES) + 3]:
            with self.subTest(self.names[number]):
                taken = self.names.pop(number)
                with self.assertRaisesRegex(look.Refused, "does not name"):
                    self.check()
                self.names.insert(number, taken)

    def test_another_version(self):
        self.names[-2] = "pkg:nuget/Npgsql@10.0.2"
        with self.assertRaisesRegex(look.Refused, "does not name"):
            self.check()

    def test_an_empty_list(self):
        self.names = []
        with self.assertRaisesRegex(look.Refused, "does not name"):
            self.check()

    def test_a_tool(self):
        for tool in sorted(look.TOOL_PACKAGES):
            self.names.append(f"pkg:deb/ubuntu/{tool}@5")
            with self.subTest(tool), self.assertRaisesRegex(look.Refused, "names tools"):
                self.check()
            self.names.pop()

    def test_another_form(self):
        with self.assertRaisesRegex(look.Refused, "another form"):
            look.check_contents({"packages": []}, LOCKS)


class Locked(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.root = pathlib.Path(folder.name)

    def read(self, groups, google=None):
        for part, name in look.PROGRAMS.items():
            place = self.root / "src" / name
            place.mkdir(parents=True, exist_ok=True)
            mine = (google or {"net10.0": {"platform.core": {"type": "Project"}}}) if part in look.PACKAGELESS else groups
            (place / "packages.lock.json").write_text(json.dumps({"version": 2, "dependencies": mine}))
        return look.locked(self.root)

    def test_right(self):
        npgsql = {"net10.0": {"platform.core": {"type": "Project"}, "Npgsql": {"type": "CentralTransitive", "resolved": "10.0.3", "contentHash": HASH[7:]}}}
        found = self.read(npgsql)
        self.assertEqual(found, {part: set() if part in look.PACKAGELESS else {("Npgsql", "10.0.3"): HASH} for part in look.PROGRAMS} | {"google": {}})
        with self.assertRaisesRegex(look.Refused, "The lock file of google names a package"):
            self.read(npgsql, google=npgsql)

    def test_another_framework(self):
        with self.assertRaisesRegex(look.Refused, "another form"):
            self.read({"net10.0": {}, "net11.0": {}})

    def test_nothing_locked(self):
        with self.assertRaisesRegex(look.Refused, "names no package"):
            self.read({"net10.0": {"platform.core": {"type": "Project"}}})


if __name__ == "__main__":
    unittest.main()
