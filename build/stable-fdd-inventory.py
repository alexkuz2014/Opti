"""Exact stable FDD preparation, derived from preview byte inspection without altering it."""
import importlib.util
from pathlib import Path

spec = importlib.util.spec_from_file_location("stable_shared_inventory", Path(__file__).with_name("preview-fdd-inventory.py"))
I = importlib.util.module_from_spec(spec)
spec.loader.exec_module(I)
from zipfile import ZipFile
import zipfile
C = I.C
require, sha, sha_bytes, pe_text, read_inputs, package_inventory, write = I.require, I.sha, I.sha_bytes, I.pe_text, I.read_inputs, I.package_inventory, I.write
SDK, HOST_VERSION, HOST_ARCHIVE, HOST_NAME, HOST_SHA, APPHOST_SHA = I.SDK, I.HOST_VERSION, I.HOST_ARCHIVE, I.HOST_NAME, I.HOST_SHA, I.APPHOST_SHA
COMMIT, VARIANTS, FORBIDDEN_PACKAGES, FORBIDDEN_LEAVES = I.COMMIT, I.VARIANTS, I.FORBIDDEN_PACKAGES, I.FORBIDDEN_LEAVES
AUX_MESSAGE, AUX_PACKAGE = I.AUX_MESSAGE, I.AUX_PACKAGE
PROJECTS = I.PROJECTS - {"Opti.AntiStutterCapture.Experimental"}
MANAGED = I.MANAGED - {"Opti.AntiStutterCapture.Experimental.dll"}

def framework_contract(files, deps, config, expected_version="2.4.0"):
    require(expected_version == "2.4.0", "stable version")
    rt = config["runtimeOptions"]
    require(rt.get("tfm") == "net10.0" and "includedFrameworks" not in rt and "framework" not in rt,
            "Expected external .NET frameworks")
    rows = rt.get("frameworks")
    require(isinstance(rows, list) and len(rows) == 2 and {x["name"]:x["version"] for x in rows} ==
            {"Microsoft.NETCore.App":"10.0.0", "Microsoft.WindowsDesktop.App":"10.0.0"}, "Unexpected shared framework contract")
    require(deps["runtimeTarget"]["name"] == C.TARGET and set(deps["targets"][C.TARGET]) == set(deps["libraries"]), "Unexpected deps target")
    packages, projects = set(), set()
    for key, desc in deps["libraries"].items():
        name, version = C.package_key(key)
        kind = desc.get("type")
        if kind == "project":
            require(name in PROJECTS and version == expected_version, "Unexpected project or source version")
            projects.add(name)
        else:
            lower = name.casefold()
            require(kind == "package" and lower not in FORBIDDEN_PACKAGES and not lower.startswith(("runtimepack.", "microsoft.netcore.app.runtime.", "microsoft.windowsdesktop.app.runtime.", "microsoft.aspnetcore.app.runtime.")), "Legacy or runtime pack shipped")
            packages.add((name, version))
    require(projects == PROJECTS, "Unexpected project graph")
    names = {p.split("/")[-1].casefold() for p in files}
    require("opti.antistuttercapture.experimental.dll" not in names and not names.intersection(FORBIDDEN_LEAVES), "Unexpected legacy ETW/native runtime member")
    if AUX_MESSAGE in files:
        packages.add(AUX_PACKAGE)
    return packages


def prepare(root, cache, sdk_root, commit, tree, expected_version="2.4.0"):
    require(expected_version == "2.4.0", "stable version")
    require(COMMIT.fullmatch(commit) and COMMIT.fullmatch(tree), "Invalid source identity")
    evidence = root / "evidence"; evidence.mkdir()
    inspect = root / "inspect"; inspect.mkdir()
    host_archive = root / "host-package" / HOST_ARCHIVE
    require(sha(host_archive) == HOST_SHA, "Official host archive hash differs")
    with zipfile.ZipFile(host_archive) as z:
        apphost_path = "runtimes/win-x64/native/apphost.exe"
        require(z.namelist().count(apphost_path) == 1, "Missing/ambiguous official apphost")
        host_data = z.read(apphost_path)
        require(sha_bytes(host_data) == APPHOST_SHA, "Official apphost bytes differ")
    host_code = pe_text(host_data)
    host_record, legal_docs = C.package(host_archive.parent, HOST_NAME, HOST_VERSION)
    require(host_record.get("nupkgSha256") == HOST_SHA and host_record.get("licenseDeclaration") == {"type":"expression","value":"MIT"}
            and host_record.get("evidence") == "package-legal-files-present-not-reviewed", "Missing official host license evidence")
    variants, package_records = {}, {(HOST_NAME,HOST_VERSION):host_record}
    for variant, name in VARIANTS.items():
        exe = root / "binaries" / name
        # Both QA composition versions accept Opti.exe; final QA parser also accepts Opti.Dev.exe.
        before = sha(exe,64*1024**2)
        info = C.bundle(exe)
        digest, files, deps, config = info[:4]
        require(digest == before == sha(exe,64*1024**2), "FDD executable changed or unexpectedly large")
        raw = exe.read_bytes()
        image = pe_text(raw)
        require(image["textSha256"] == host_code["textSha256"] and image["certificateDirectory"] == [0,0], "FDD host code or unsigned disposition differs")
        packages = framework_contract(files,deps,config,expected_version)
        roots={"source":(root/"sources"/variant).resolve(), "nuget":cache.resolve(), "sdk":sdk_root.resolve()}
        host, inputs=read_inputs(root/"input-records"/(variant+".txt"),roots)
        member_rows={}; spans=[]; folder=inspect/variant;folder.mkdir()
        for member,(offset,size,compressed,kind) in files.items():
            require(compressed == 0 and offset >= image["sectionEnd"] and size > 0, "Unexpected compression or host/member overlap")
            spans.append((offset,offset+size))
            data=raw[offset:offset+size]
            require(len(data)==size, "Truncated member")
            h=sha_bytes(data); selected=inputs.pop(member.casefold(),None)
            require(selected is not None and selected["sha256"] == h, "FDD member differs from recorded publish input")
            member_rows[member]={"bytes":size,"sha256":h,"input":selected["source"]}
            if member in MANAGED: (folder/member).write_bytes(data)
        spans.sort(); require(all(b[0]>=a[1] for a,b in zip(spans,spans[1:])), "Overlapping embedded members")
        require(MANAGED.issubset(files), "Missing embedded guard/metadata assemblies")
        # FilesToBundle may include the customized intermediate PE. Never treat it as a manifest member.
        require(all(p["path"].casefold() == "opti.exe" for p in inputs.values()), "Unexpected omitted publish input")
        own = {p+".dll" for p in PROJECTS} | {"Opti.deps.json","Opti.runtimeconfig.json"}
        external = {m:row for m,row in member_rows.items() if m not in own}
        records, docs, matches=package_inventory(cache,packages,external)
        require(all(matches[m] for m in external), "Unattributed external FDD member")
        for m,row in external.items(): row["exactPackageMatches"]=matches[m]
        for m in own & files.keys(): member_rows[m]["sourceKind"]="Opti project or bundle metadata"
        for record in records:
            key=record["name"],record["version"]
            require(key not in package_records or record == package_records[key],"Variant package mismatch")
            package_records[key]=record
        for path,data in docs.items():
            require(path not in legal_docs or legal_docs[path] == data,"Conflicting variant legal text")
            legal_docs[path]=data
        variants[variant]={"artifact":name,"sha256":digest,"bytes":len(raw),"manifestMembers":member_rows,
                           "frameworks":config["runtimeOptions"]["frameworks"],"runtimePacksIncluded":False,
                           "legacyTraceEventIncluded":False,"host":host,"hostTextSha256":image["textSha256"],
                           "officialHostArchiveSha256":HOST_SHA,"packageIdentities":sorted(f"{a}/{b}" for a,b in packages)}
    require(variants["ordinary"]["packageIdentities"]==variants["dev"]["packageIdentities"], "Variants have different external package graph")
    for path,data in legal_docs.items():
        rel=C.safe_path(path); destination=evidence.joinpath(*rel.parts);destination.parent.mkdir(parents=True,exist_ok=True)
        require(not destination.exists(), "Duplicate legal evidence")
        destination.write_bytes(data)
    write(evidence/"fdd-inventory.json",{"status":"REVIEW_REQUIRED_NOT_RELEASE_APPROVAL","source":{"commit":commit,"tree":tree,"version":expected_version,"sdk":SDK},
           "runtimePrerequisite":{"name":"Microsoft .NET Desktop Runtime x64","requiredRunnerVersion":HOST_VERSION,"official":"https://dotnet.microsoft.com/en-us/download/dotnet/10.0"},
           "variants":variants,"packages":list(package_records.values()),"notes":"Package declarations and exact bytes are evidence, not concluded redistribution rights. No shipped shared runtime; host remains licensed. Review notices and native components separately."})
