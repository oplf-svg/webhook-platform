"""Looks into the image before it is published. Nothing of it is run.

  image_look.py IMAGE.tar COMMIT             checks it, and prints the two fingerprints that the next jobs need
  image_look.py IMAGE.tar --contents FILE    checks a list of contents (SPDX) against the packages that are locked
  image_look.py IMAGE.tar --same LIST        checks that /app holds, byte for byte, what a second build listed (again.py)

What it does not check: whether the programs do what they should. That is what the tests are for.
"""

import base64
import contextlib
import gzip
import hashlib
import json
import pathlib
import re
import sys
import tarfile
import urllib.request
import zlib

ROOT = pathlib.Path(__file__).resolve().parents[2]
PLATFORM = ("linux", "amd64")
TAG = "webhook-platform:new"
SOURCE = "https://github.com/oplf-svg/webhook-platform"
FROM = re.compile(r"FROM (mcr\.microsoft\.com)/(dotnet/aspnet):(10\.0\.\d+)-noble-chiseled@(sha256:[0-9a-f]{64})")
OURS = {"ASPNETCORE_HTTP_PORTS": "8080", "DOTNET_hostBuilder__reloadConfigOnChange": "false", "DOTNET_EnableDiagnostics": "0", "DOTNET_gcServer": "0"}
PROGRAMS = {"api": "Platform.Api", "worker": "Platform.Worker", "lambda": "Platform.Lambda", "google": "Platform.Google", "healer": "Platform.HealerAws"}
# What each wants to run on. The receiver for AWS runs on Lambda's own .NET, which has no ASP.NET, and needs nothing of the database.
# The receiver for Google runs in this image on Cloud Run, with ASP.NET.
FRAMEWORKS = {"api": {"Microsoft.AspNetCore.App"}, "worker": {"Microsoft.AspNetCore.App"}, "lambda": {"Microsoft.NETCore.App"}, "google": {"Microsoft.AspNetCore.App"}, "healer": {"Microsoft.NETCore.App"}}
# What runs on Lambda's own .NET asks for nothing but that.
ON_LAMBDA = {"lambda", "healer"}
# Neither receiver needs anything of the database, nor anything of the other's cloud.
WITHOUT = {"lambda": {"Platform.Data.dll", "Npgsql.dll", "Platform.Google.dll"}, "google": {"Platform.Data.dll", "Npgsql.dll", "Platform.Lambda.dll", "AWSSDK.Core.dll"},
           # The healer sees only what anybody sees who asks the receiver, so it holds nothing of any receiver.
           "healer": {"Platform.Core.dll", "Platform.Receiving.dll", "Platform.Data.dll", "Npgsql.dll", "Platform.Lambda.dll", "Platform.Google.dll"}}
# The receiver for Google speaks to Google over HTTP with .NET's own client: it brings no package at all, of Google's or anybody's.
# A package there would be code from outside that the tests of the store never chose.
PACKAGELESS = {"google"}
# And it holds exactly these files, so that nothing comes along unnamed, even a file that no deps.json names.
ONLY = {"google": {f"{name}{end}" for name in ("Platform.Google", "Platform.Receiving", "Platform.Core") for end in (".dll", ".pdb")} | {"Platform.Google.deps.json", "Platform.Google.runtimeconfig.json"},
        "healer": {f"{name}{end}" for name in ("Platform.HealerAws", "Platform.Healer") for end in (".dll", ".pdb")} | {"Platform.HealerAws.deps.json", "Platform.HealerAws.runtimeconfig.json"}
        | {f"{name}.dll" for name in ("Amazon.Lambda.Core", "AWSSDK.Core", "AWSSDK.DynamoDBv2", "AWSSDK.Extensions.Numerics", "AWSSDK.Lambda", "System.IO.Hashing")}}
# What Lambda's managed .NET loads from the function's own folder, by its deps.json, before it ever calls the handler: its own
# program needs Amazon.Lambda.Core and takes it only from there. Without it every start ends at once and every call is
# answered with 502, so an image without it must not be published.
LOADED = {"lambda": {"Amazon.Lambda.Core"}, "healer": {"Amazon.Lambda.Core"}}
# Ours that a program brings along beside what MARKS names: it has to be of this commit too.
BESIDE = {"healer": ("Platform.Healer.dll",)}
# Whoever can change one of these can stand in for the database. Amazon's three roots for London are of May 2021 and last until
# 2061 and 2121. Read on 24 November 2026 from https://truststore.pki.rds.amazonaws.com/eu-west-2/eu-west-2-bundle.pem
CERTIFICATES = {"app/certificates/aws-rds-eu-west-2.pem": "sha256:17c557502061c4879b844fff983288a2fb07d520f4cf2a5de60f5cda800a4494"}
# On Azure the programs check the database's server with verify-full against the roots of the system, which come with the base:
# these two are the ones that Azure Database for PostgreSQL's certificates chain to. Fingerprints of the certificates themselves.
ROOTS_FILE = "etc/ssl/certs/ca-certificates.crt"
ROOTS = {
    "DigiCert Global Root G2": "sha256:cb3ccbb76031e5e0138f8dd39a23f9de47ffc35e43c1144cea27d46a5ab1cb5f",
    "Microsoft RSA Root Certificate Authority 2017": "sha256:c741f70f4b2a8d88bf2e71c14122ef53ef10eba0cfa5e64cfa20f418853073e0",
}
# The Apache License 2.0, letter by letter as on https://www.apache.org/licenses/LICENSE-2.0.txt
APACHE = "sha256:c71d239df91726fc519c6eb72d318ec65820627232b2f796219e87dcf35d0ab4"
HOME = "https://github.com/oplf-svg"
PLACES = {*PROGRAMS, "certificates", "licenses"}
INSIDE = tuple(f"app/{part}/" for part in PROGRAMS)
# Nothing with which somebody could work in there. The last one has to be found, or nothing was looked at.
TOOLS = {"sh", "bash", "dash", "ash", "busybox", "apt", "apt-get", "dpkg", "curl", "wget", "perl", "python3", "openssl"}
# Text in a .NET file is UTF-16. The second word is always there, so it shows that such text is found at all.
MARKS = {"Platform.Core.dll": ("PLATFORM_FAULT", "order.placed"), "Platform.Data.dll": ("PLATFORM_SQL", "select pg_advisory_xact_lock")}
# Where mail addresses end. Large only if the whole domain is: "@System.IO" is a name in a .pdb, not an address.
ENDS = "com|org|net|edu|gov|io|dev|app|ai|me|info|co|eu|uk|ie|es|cat|gal|fr|de|at|ch|it|nl|be|pt|pl|se|no|dk|us|ca|mx|ar|cl|pe|br|local"
# Whoever pushes an image publishes it: nobody has to agree any more, and it cannot be taken back. So this is the last gate. What
# is found is never printed, because everybody can read the log. These are forms of private text, not a list of it. GitHub's
# machines build in /home/runner, and the base has a /home/app.
PRIVATE = {
    "the folder of a person": r"/Users/(?:\w|[^\x00-\x7f])|/home/(?!runner/|app\b)(?:\w|[^\x00-\x7f])|(?i:[a-z]:\\{1,2}users\\{1,2}\w)",
    "a mail address": rf"@(?:(?:[\w-]{{1,63}}\.){{1,5}}(?:{ENDS})|(?:[A-Z0-9_-]{{1,63}}\.){{1,5}}(?:{ENDS.upper()}))(?!\w)",
    "a key": r"-----BEGIN [A-Z ]{0,20}PRIVATE KEY|gh[opsur]_\w{30}|github_pat_\w{20}|(?:AKIA|ASIA)[A-Z0-9]{16}|(?:Account|SharedAccess)Key=[\w+/]{20}|[?&]sig=[\w%+/-]{20}|AIza[\w-]{30}|sk-ant-[\w-]{20}|[rs]k_live_\w{16}|npm_\w{30}|xox[abeprs]-[\w-]{10}|whsec_[\w+/]{24}|eyJ[\w-]{16,512}\.eyJ|(?i:aws_secret_access_key)[\"']? {0,3}[=:] {0,3}[\"']?[\w/+]{40}",
    "a password": r"(?i:password|pwd) {0,3}= {0,3}(?:(?![;\"'{<])[!-~]){3}|(?i:password|pwd) {0,3}= {0,3}[\"'](?:(?![{<$\"'])[!-~]){3}|(?i:\"\w{0,20}(?:password|pwd)\" {0,3}: {0,3}\"[^\"{<])|\w{2,20}://[\w.%-]{0,64}:(?![{<$])[!-.0-?A-~]{1,64}@\w",
    "the number of an account": r"(?<!\w)\d{12}(?!\w)|[0-9A-Fa-f]{8}(?:-[0-9A-Fa-f]{4}){3}-[0-9A-Fa-f]{12}",
}
# What can be looked into, and how it begins. A file of another kind could hold anything.
READABLE = {".dll": b"MZ", ".pdb": b"BSJB", ".json": b"{"}
BASE_PACKAGES = {"base-files", "ca-certificates", "libc6", "libgcc-s1", "libssl3t64", "libstdc++6"}
# Not "openssl": the base names that package, but holds only its empty folders and not the program. TOOLS looks for the program.
TOOL_PACKAGES = {"apt", "bash", "busybox", "coreutils", "curl", "dash", "dpkg", "perl-base", "python3-minimal", "wget"}
KINDS = "application/vnd.oci.image.index.v1+json, application/vnd.docker.distribution.manifest.list.v2+json, application/vnd.oci.image.manifest.v1+json, application/vnd.docker.distribution.manifest.v2+json"


class Refused(Exception):
    pass


def need(right, what):
    if not right:
        raise Refused(what)


def looks_private(text):
    """Whether words could show something private. A name in a layer has no slash in front, so it is tried with one too."""
    return any(re.search(pattern, one, re.ASCII) for pattern in PRIVATE.values() for one in (text, re.sub(r"(?<![\w./-])(?=[\w.-]+/)", "/", text)))


def fingerprint(data):
    return f"sha256:{hashlib.sha256(data).hexdigest()}"


def get(address):
    """Reads from a registry that asks for no sign-in."""
    request = urllib.request.Request(address, headers={"Accept": KINDS})
    with urllib.request.urlopen(request, timeout=30) as answer:
        return answer.read(8 * 1024 * 1024)


def base_config(dockerfile, fetch=get):
    """What the base says about itself. Each step is checked against the fingerprint that the step before it named."""
    need(not re.search(r"(?im)^#\s*(syntax|escape|check)\s*=", dockerfile), "The Dockerfile asks for another reader.")
    lines = [line for line in dockerfile.splitlines() if line and not line.startswith("#")]
    found = FROM.fullmatch(lines[0]) if lines else None
    need(found, "The Dockerfile does not start from Microsoft's image at a fingerprint.")
    words = {line.split()[0] for line in re.sub(r"\\\n", " ", "\n".join(lines)).splitlines() if not line.startswith(" ")}
    need(words <= {"FROM", "WORKDIR", "COPY", "ENV", "LABEL", "EXPOSE", "USER", "STOPSIGNAL", "ENTRYPOINT", "CMD"}, f"The Dockerfile does more than copy: {sorted(words)}.")
    host, name, version, wanted = found.groups()

    def read(kind, digest):
        data = fetch(f"https://{host}/v2/{name}/{kind}/{digest}")
        need(fingerprint(data) == digest, f"The registry gave something else for {digest}.")
        return json.loads(data)

    ours = [one["digest"] for one in read("manifests", wanted)["manifests"] if (one["platform"]["os"], one["platform"]["architecture"]) == PLATFORM]
    need(len(ours) == 1, "The base is not there for this kind of processor, or twice.")
    config = read("blobs", read("manifests", ours[0])["config"]["digest"])
    need(f"DOTNET_VERSION={version}" in config["config"]["Env"], "The base holds another version than its name says.")
    return config


class Image:
    """A file that "docker save" has written."""

    def __init__(self, path):
        self.path = pathlib.Path(path)
        self.tar = tarfile.open(self.path)
        try:
            self.read_settings()
        except BaseException:
            self.close()
            raise

    def close(self):
        self.tar.close()

    def read_settings(self):
        images = json.loads(self.read("manifest.json"))
        need(len(images) == 1 and images[0]["RepoTags"] == [TAG], "The file does not hold exactly the one image.")
        data = self.read(images[0]["Config"])
        self.id, self.text = fingerprint(data), data
        need(images[0]["Config"].rpartition("/")[2].removesuffix(".json") == self.id[7:], "The settings are not the ones that the file names.")
        self.config = json.loads(data)
        self.layers = images[0]["Layers"]
        need(len(self.layers) == len(self.config["rootfs"]["diff_ids"]), "A layer is missing.")

    def read(self, name):
        return self.tar.extractfile(name).read()

    def layer(self, number):
        """The files of one layer, after its fingerprint was checked."""
        file = self.tar.extractfile(self.layers[number])
        if file.read(2) == b"\x1f\x8b":
            file.seek(0)
            file = gzip.GzipFile(fileobj=file)
        file.seek(0)
        hashed = hashlib.sha256()
        while part := file.read(1 << 20):
            hashed.update(part)
        need(f"sha256:{hashed.hexdigest()}" == self.config["rootfs"]["diff_ids"][number], f"Layer {number} is not the one that the settings name.")
        file.seek(0)
        return tarfile.open(fileobj=file, mode="r:")


def settings(lines):
    return dict(line.split("=", 1) for line in lines)


def check_settings(image, base, commit):
    config = image.config["config"]
    need((image.config["os"], image.config["architecture"]) == PLATFORM, "The image is for another kind of machine.")
    wanted = {
        "User": "1654:1654", "WorkingDir": "/app", "Entrypoint": ["/usr/bin/dotnet"], "Cmd": ["/app/api/Platform.Api.dll"],
        "ExposedPorts": {"8080/tcp": {}}, "StopSignal": "SIGTERM", "Volumes": None, "Healthcheck": None, "OnBuild": None,
    }
    for name, value in wanted.items():
        need((config.get(name) or None) == value, f"{name} is not {value!r}.")
    need(settings(config["Env"]) == settings(base["config"]["Env"]) | OURS, "The settings inside are not those of the base and ours.")
    labels = config.get("Labels") or {}
    need(labels.get("org.opencontainers.image.revision") == commit, "The image does not name this commit.")
    need(labels.get("org.opencontainers.image.source") == SOURCE, "The image does not name this repo.")


def check_files(image, base):
    below = base["rootfs"]["diff_ids"]
    need(image.config["rootfs"]["diff_ids"][: len(below)] == below, "The image does not stand on the base that the Dockerfile names.")
    # One for each COPY of the Dockerfile, and one for WORKDIR.
    need(1 <= len(image.layers) - len(below) <= 8, "The image has another number of layers than the Dockerfile makes.")
    files, names, said = {}, set(), []
    for number in range(len(image.layers)):
        layer = image.layer(number)
        for member in layer:
            path = member.name.removeprefix("./").rstrip("/")
            # Not the folders: the base has an empty one for "dpkg", because a list of its packages lies there.
            if not member.isdir():
                names.add(path.rpartition("/")[2])
            if number < len(below):
                continue
            said += [member.name, member.linkname, member.uname, member.gname, *(f"{key}={value}" for key, value in member.pax_headers.items())]
            need(path == "app" or path.startswith("app/"), f"{path} is outside of /app.")
            need(".." not in path.split("/") and ".wh." not in path, f"{path} changes what is below.")
            # Docker would write app/api/./x to app/api/x, and this look would take them for two files.
            need(not {"", "."} & set(path.split("/")), f"{path} is written in another way than its plain name.")
            need(path == "app" or path.split("/")[1] in PLACES and (path.count("/") > 1 or member.isdir()), f"{path} is in a place that nobody knows.")
            need(member.isfile() or member.isdir(), f"{path} is not a plain file.")
            need((member.uid, member.gid) == (0, 0), f"{path} does not belong to root.")
            need(not member.mode & 0o7022, f"{path} could be changed, or runs as somebody else.")
            need(member.mode & (0o555 if member.isdir() else 0o444) == (0o555 if member.isdir() else 0o444), f"{path} cannot be read by everybody.")
            if member.isfile():
                need(path not in files, f"{path} is there twice.")
                files[path] = layer.extractfile(member).read()
        if number >= len(below):
            # Python ends a layer at a head that it cannot read, without a word. Docker would read on.
            layer.fileobj.seek(layer.offset)
            while part := layer.fileobj.read(1 << 20):
                need(not part.strip(b"\0"), f"Layer {number} goes on behind what can be read.")
    need("dotnet" in names, "dotnet was not found, so the layers were not really looked into.")
    need(not names & TOOLS, f"There are tools inside: {sorted(names & TOOLS)}.")
    return files, "\n".join(said).encode()


def check_certificates(files):
    there = {path: data for path, data in files.items() if path.startswith("app/certificates/")}
    need(set(there) == set(CERTIFICATES), f"The certificates are not the ones that are known: {sorted(set(there) ^ set(CERTIFICATES))}.")
    for path, data in there.items():
        need(fingerprint(data) == CERTIFICATES[path], f"{path} is not the one that is known.")


def check_roots(image, base):
    """The roots that the base brings, read from its own layers: the last copy of the file wins, as in the running box."""
    bundle = None
    for number in range(len(base["rootfs"]["diff_ids"])):
        for member in image.layer(number):
            if member.name.removeprefix("./") == ROOTS_FILE:
                need(member.isfile(), f"/{ROOTS_FILE} is not a plain file.")
                bundle = image.layer(number).extractfile(member).read()
    need(bundle is not None, f"The base has no /{ROOTS_FILE}, so no server can be checked against its roots.")
    there = {fingerprint(base64.b64decode(b"".join(block.split()))) for block in re.findall(rb"-----BEGIN CERTIFICATE-----(.*?)-----END CERTIFICATE-----", bundle, re.S)}
    missing = sorted(name for name, known in ROOTS.items() if known not in there)
    need(not missing, f"The roots of the base do not hold {missing}, so Azure's database cannot be checked.")


def check_licences(files, labels, locks):
    """Our licence, whose it is, and the licence of every package that comes along: most of them ask for that."""
    there = {path.removeprefix("app/licenses/"): data for path, data in files.items() if path.startswith("app/licenses/")}
    wanted = {"LICENSE", "NOTICE"} | {f"{package.lower()}.txt" for packages in locks.values() for package, _ in packages}
    need(set(there) == wanted, f"The licences are not those of what is inside: {sorted(set(there) ^ wanted)}.")
    need(fingerprint(there["LICENSE"]) == APACHE, "LICENSE is not the Apache License 2.0, letter by letter.")
    lines = [line for line in there["NOTICE"].decode("utf-8").splitlines() if line.lower().startswith("copyright")]
    found = re.fullmatch(r"Copyright 20\d\d (\S.{0,60}\S)", lines[0]) if len(lines) == 1 else None
    need(found, "NOTICE does not say in one line whose it is.")
    need("OWNER_NAME" not in found.group(1), "The name in NOTICE is not filled in yet.")
    need(labels.get("org.opencontainers.image.authors") == f"{found.group(1)}, {HOME}", "The image names somebody else than NOTICE.")
    need(labels.get("org.opencontainers.image.licenses") == "Apache-2.0", "The image names another licence.")
    for name, data in there.items():
        need(len(data) > 200 or name == "NOTICE", f"{name} is too short to be a licence.")


def packed(data):
    """What a compiler has packed into a file: four bytes with the length, and then the text. It does that with the sources that
    it made itself, in a .pdb, and with a .pdb that stands in a program."""
    rest = memoryview(data)
    for at in range(len(data) - 4):
        size = int.from_bytes(rest[at : at + 4], "little")
        with contextlib.suppress(zlib.error):
            text = zlib.decompressobj(-zlib.MAX_WBITS).decompress(rest[at + 4 :], size + 1)
            if len(text) == size > 0:
                yield text


def texts(data):
    """A file in each form of text that .NET has. Names are UTF-8. Strings are UTF-16, and one can begin at any byte."""
    yield from (data.decode("latin-1"), data.decode("utf-16-le", "replace"), data[1:].decode("utf-16-le", "replace"))
    for inside in packed(data):
        yield from texts(inside)


def from_packages(deps):
    """The DLLs that deps.json names as a package's, each where it lies in the program's folder. A package need not be called like
    its DLL, and need not bring one."""
    found = set()
    for target in deps.get("targets", {}).values():
        for key, library in target.items():
            if deps["libraries"][key]["type"] == "package":
                found |= {asset.rpartition("/")[2] for asset in library.get("runtime", {})}
                found |= {f"{how['locale']}/{asset.rpartition('/')[2]}" for asset, how in library.get("resources", {}).items()}
                found |= set(library.get("runtimeTargets", {}))
    return found


def check_private(things, locks):
    # What a package of somebody else brings is public already, whatever is in it, and the lock file holds its fingerprint.
    theirs = {place for part, packages in locks.items() for package, _ in packages for place in (f"app/{part}/{package}.dll", f"app/licenses/{package.lower()}.txt")}
    for name, data in things.items():
        if name in theirs:
            continue
        need(not name.startswith(INSIDE) or any(name.endswith(end) and data.startswith(begin) for end, begin in READABLE.items()), f"{name} is of a kind that nobody looks into.")
        forms = list(texts(data))
        if name.endswith(".json"):
            # In JSON a letter can be written as its number.
            with contextlib.suppress(ValueError):
                forms.append(json.dumps(json.loads(data), ensure_ascii=False))
        for what, pattern in PRIVATE.items():
            need(not any(re.search(pattern, text, re.ASCII) for text in forms), f"{name} holds {what}.")


def check_programs(files, locks, commit):
    for path, data in files.items():
        need(not data.startswith((b"\x7fELF", b"#!", b"\xcf\xfa\xed\xfe", b"\xca\xfe\xba\xbe")), f"{path} is a program for one kind of machine.")
        # There is always the commit in it, so it shows that packed text is found at all.
        need(not path.endswith(".pdb") or any(f"+{commit}".encode() in text for text in packed(data)), f"What is packed into {path} was not really looked into.")
    for part, name in PROGRAMS.items():
        need({f"app/{part}/{name}.dll", f"app/{part}/{name}.runtimeconfig.json", f"app/{part}/{name}.deps.json"} <= set(files), f"{part} is not complete.")
        frameworks = json.loads(files[f"app/{part}/{name}.runtimeconfig.json"])["runtimeOptions"]
        frameworks = frameworks.get("frameworks") or [frameworks["framework"]]
        names = {one["name"] for one in frameworks}
        need(FRAMEWORKS[part] <= names and (part not in ON_LAMBDA or names == FRAMEWORKS[part]) and all(one["version"].startswith("10.0.") for one in frameworks), f"{part} wants another runtime than the base has.")
        need(not any(f"app/{part}/{dll}" in files for dll in WITHOUT.get(part, ())), f"{part} holds what it must not need.")
        deps = json.loads(files[f"app/{part}/{name}.deps.json"])
        inside = {tuple(key.split("/")): value["sha512"] for key, value in deps["libraries"].items() if value["type"] != "project"}
        # Only what the lock file says is printed: the rest is the image's word.
        need(inside == locks[part], f"The packages of {part} are not the locked ones: {len(set(inside.items()) - set(locks[part].items()))} other, and of the locked ones {sorted(set(locks[part]) - set(inside))} are missing.")
        if part in ONLY:
            other = sorted(path for path in files if path.startswith(f"app/{part}/") and path.removeprefix(f"app/{part}/") not in ONLY[part])
            need(not other, f"{part} holds files that it must not: {other}.")
        for package in LOADED.get(part, ()):
            named = {pathlib.PurePosixPath(asset).name for target in deps.get("targets", {}).values() for key, library in target.items() if key.split("/")[0] == package for asset in library.get("runtime", {})}
            need(f"{package}.dll" in named and f"app/{part}/{package}.dll" in files, f"{part} lacks {package}, which Lambda's runtime loads from it.")
        marks = {dll: mark for dll, mark in MARKS.items() if dll not in WITHOUT.get(part, ())}
        for dll in (f"{name}.dll", *marks, *BESIDE.get(part, ())):
            need(f"+{commit}".encode() in files.get(f"app/{part}/{dll}", b""), f"{dll} of {part} was not made from this commit.")
        for dll, (mark, always) in marks.items():
            data = files.get(f"app/{part}/{dll}", b"")
            need(always.encode("utf-16-le") in data, f"{dll} of {part} was not really looked into.")
            need(mark.encode("utf-16-le") not in data, f"{dll} of {part} is of the test build.")
        # Every other DLL is ours too, unless a package brings it.
        theirs = from_packages(deps)
        for path, data in files.items():
            if path.startswith(f"app/{part}/") and path.endswith(".dll"):
                inside = path.removeprefix(f"app/{part}/")
                need(f"+{commit}".encode() in data or inside in theirs and not inside.startswith("Platform."), f"{path} was not made from this commit.")


def locked(root=ROOT):
    """The packages that each program may bring, from the lock files."""
    result = {}
    for part, name in PROGRAMS.items():
        groups = json.loads((root / "src" / name / "packages.lock.json").read_text(encoding="utf-8"))["dependencies"]
        need(list(groups) == ["net10.0"], f"The lock file of {part} has another form.")
        result[part] = {(package, value["resolved"]): f"sha512-{value['contentHash']}" for package, value in groups["net10.0"].items() if value["type"] != "Project"}
        if part in PACKAGELESS:
            need(not result[part], f"The lock file of {part} names a package, and {part} must bring none: {sorted(result[part])}.")
        else:
            need(result[part], f"The lock file of {part} names no package.")
    return result


def check_contents(contents, locks):
    """The list has to name what we know is inside. A tool that cannot read such an image would say nothing and be green."""
    need(contents.get("spdxVersion") == "SPDX-2.3", "The list has another form.")
    packages = [ref["referenceLocator"] for one in contents["packages"] for ref in one.get("externalRefs", []) if ref["referenceType"] == "purl"]
    debs = {found.group(1) for one in packages if (found := re.match(r"pkg:deb/ubuntu/([^@]+)@", one.replace("%2B", "+").replace("%2b", "+")))}
    nugets = {found.groups() for one in packages if (found := re.match(r"pkg:nuget/([^@]+)@([^?]+)", one))}
    need(BASE_PACKAGES <= debs, f"The list does not name what the base holds: {sorted(BASE_PACKAGES - debs)}. It names {len(debs)} of Ubuntu.")
    need(not debs & TOOL_PACKAGES, f"The list names tools: {sorted(debs & TOOL_PACKAGES)}.")
    missing = {package for packages in locks.values() for package in packages} - nugets
    need(not missing, f"The list does not name {sorted(missing)}. It names {len(nugets)} of .NET.")
    return len(debs), len(nugets)


def listed(folder):
    """Each file of a folder that holds what /app is to hold, with its fingerprint."""
    result = {}
    for path in pathlib.Path(folder).rglob("*"):
        need(not path.is_symlink() and (path.is_file() or path.is_dir()), f"{path} is not a plain file.")
        if path.is_file():
            result[path.relative_to(folder).as_posix()] = fingerprint(path.read_bytes())
    need(result, f"There is no file in {folder}.")
    return dict(sorted(result.items()))


def check_same(path, again):
    """The files under /app of the image, layer over layer, against the list of the second build."""
    with contextlib.suppress(ValueError):
        again = json.loads(again)
    need(isinstance(again, dict) and again, "There is no list of the second build.")
    files = {}
    with contextlib.closing(Image(path)) as image:
        for number in range(len(image.layers)):
            layer = image.layer(number)
            for member in layer:
                name = member.name.removeprefix("./")
                if name.startswith("app/") and not member.isdir():
                    need(member.isfile() and ".wh." not in name, f"{name} is not a plain file.")
                    files[name.removeprefix("app/")] = fingerprint(layer.extractfile(member).read())
    differences = [f"only in the image: {name}" for name in sorted(files.keys() - again.keys())]
    differences += [f"only in the second build: {name}" for name in sorted(again.keys() - files.keys())]
    differences += [f"other bytes: {name}" for name in sorted(files.keys() & again.keys()) if files[name] != again[name]]
    need(not differences, "\n  ".join(["The two builds are not the same.", *differences]))
    return len(files)


def look(path, commit, base, locks):
    with contextlib.closing(Image(path)) as image:
        check_settings(image, base, commit)
        files, said = check_files(image, base)
        check_certificates(files)
        check_roots(image, base)
        check_licences(files, image.config["config"].get("Labels") or {}, locks)
        check_programs(files, locks, commit)
        # The settings as they stand there, and as they are read: a word can be written in two ways.
        text = image.text + b"\n" + json.dumps(image.config, ensure_ascii=False).encode()
        check_private({"The text of the settings": text, "The name of a file": said} | files, locks)
        return image, files


def main(arguments):
    try:
        if len(arguments) == 3 and arguments[1] == "--contents":
            debs, nugets = check_contents(json.loads(pathlib.Path(arguments[2]).read_text(encoding="utf-8")), locked())
            print(f"The list names {debs} packages of Ubuntu and {nugets} of .NET.", file=sys.stderr)
            return 0
        if len(arguments) == 3 and arguments[1] == "--same":
            print(f"Both builds gave the same {check_same(arguments[0], arguments[2])} files.", file=sys.stderr)
            return 0
        if len(arguments) != 2 or not re.fullmatch(r"[0-9a-f]{40}", arguments[1]):
            print(__doc__, file=sys.stderr)
            return 2
        base = base_config((ROOT / "Dockerfile").read_text(encoding="utf-8"))
        locks = locked()
        try:
            image, files = look(arguments[0], arguments[1], base, locks)
        except Refused:
            raise
        except Exception as problem:
            # What it would say could come from the image.
            raise Refused(f"something could not be read ({type(problem).__name__}).") from None
    except Refused as problem:
        # It can name a file or a package, and everybody can read the log.
        print(f"Refused: {'something that looks private, so it is not said here.' if looks_private(str(problem)) else problem}", file=sys.stderr)
        return 1
    print(f"tar={hashlib.sha256(image.path.read_bytes()).hexdigest()}")
    print(f"config={image.id}")
    for path, data in sorted(files.items()):
        print(f"{fingerprint(data)} {len(data):>9,} {path}", file=sys.stderr)
    # Only reached when check_roots found both in the base's own layers.
    print(f"The base holds the roots of Azure's database: {', '.join(sorted(ROOTS))}.", file=sys.stderr)
    print(f"{len(files)} files of ours, {sum(map(len, files.values())):,} bytes, on {len(base['rootfs']['diff_ids'])} layers of the base.", file=sys.stderr)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
