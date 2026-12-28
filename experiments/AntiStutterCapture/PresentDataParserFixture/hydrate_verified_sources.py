"""Private engineering inputs only. No package install, third-party script,
source checkout executable, provider/API call, build, or binary execution.
Exact raw files and two small source archives; extract only locked members."""
from __future__ import annotations
import argparse, concurrent.futures, hashlib, io, json, pathlib, re, stat, tarfile
import urllib.error, urllib.parse, urllib.request

HERE = pathlib.Path(__file__).resolve().parent
PIN = "95d0312ab564d89f4b98278a3501ba347259f6cb"
TREE = "88504671cba4be84da821bf0648c63b11f0366c1"
BASELINE = "120deac3062162151622ca4860575a33844ba10b"
VENDOR_ARCHIVES = {
    "cereal": ("USCiLab/cereal", "v1.3.2", "385903", "98d306d6292789129675f1c5c5aedcb90cfcc1029c4482893a8f9b23f3c9755e5ed4762d7a528f215345cae6392e87cd8d89467115b6f031b41c8673d6b4b109"),
    "concurrentqueue": ("cameron314/concurrentqueue", "v1.0.4", "1566231", "a27306d1a7ad725daf5155a8e33a93efd29839708b2147ba703d036c4a92e04cbd8a505d804d2596ccb4dd797e88aca030b1cb34a4eaf09c45abb0ab55e604ea"),
}
RESERVED = {"CON", "PRN", "AUX", "NUL", *(f"COM{i}" for i in range(1,10)), *(f"LPT{i}" for i in range(1,10))}

class Refuse(RuntimeError):
    pass

def need(ok: bool, why: str) -> None:
    if not ok:
        raise Refuse(why)

def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()

def split_path(value: str) -> tuple[str,...]:
    need(isinstance(value,str) and 0 < len(value) <= 512, "invalid path length")
    parts = tuple(value.split("/"))
    need(all(re.fullmatch(r"[A-Za-z0-9_.-]+", p) and p not in (".","..") and not p.endswith(".") and p.split(".")[0].upper() not in RESERVED for p in parts), "unsafe locked path")
    return parts

def source_allowed(path: str) -> bool:
    return (path in ("LICENSE.txt","THIRD_PARTY.txt","IntelPresentMon/PresentMonAPI2/PresentMonAPI.h") or
            (path.startswith("PresentData/") and "PresentMonTraceSession" not in path) or
            (path.startswith("IntelPresentMon/CommonUtilities/") and not any(s in path for s in ("/ref/gen/","GeneratedReflection","/pipe/","/cli/","NamedPipeMarshall")))) and path.endswith((".cpp",".h",".hpp",".txt"))

def loads() -> tuple[dict,dict,str,str]:
    a=(HERE/"source-lock.json").read_bytes(); b=(HERE/"header-archives-lock.json").read_bytes()
    s=json.loads(a); h=json.loads(b)
    need(s["repository"]=="GameTechDev/PresentMon" and s["tag"]=="v2.6.1" and s["commit"]==PIN and s["tree"]==TREE, "source pin")
    need(len(s["files"])==97 and s["source_count"]==sum(x["role"]=="translation-unit" for x in s["files"])==32, "source closure bounds")
    paths=[]
    for row in s["files"]:
        path=row["path"]; split_path(path); need(source_allowed(path), "restricted source path")
        need((row["role"]=="translation-unit")==path.endswith(".cpp") and 0<row["bytes"]<=1024*1024 and re.fullmatch(r"[0-9a-f]{64}",row["sha256"]) is not None and re.fullmatch(r"[0-9a-f]{40}",row["git_blob"]) is not None, "invalid source lock row")
        paths.append(path.casefold())
    need(len(set(paths))==len(paths), "duplicate locked source")
    need(h["vcpkg_baseline"]==BASELINE and len(h["headers"])==2 and {d["name"] for d in h["headers"]}==set(VENDOR_ARCHIVES), "archive pin")
    total=set()
    for d in h["headers"]:
        repo,ref,size,digest=VENDOR_ARCHIVES[d["name"]]
        need(d["repository"]==repo and d["ref"]==ref and str(d["bytes"])==size and d["sha512"]==digest and d["url"]==f"https://github.com/{repo}/archive/{ref}.tar.gz", "archive exact source pin")
        need(len(d["members"])==(89 if d["name"]=="cereal" else 3), "archive header count")
        selected=set()
        for row in d["members"]:
            split_path(row["member"]); split_path(row["include_path"])
            if d["name"]=="cereal":
                need(row["member"]==f"{d['root']}/include/{row['include_path']}" and row["include_path"].startswith("cereal/"), "not cereal header")
            else:
                leaf=row["include_path"].rsplit("/",1)[-1]
                need(leaf in ("concurrentqueue.h","blockingconcurrentqueue.h","lightweightsemaphore.h") and row["include_path"]=="concurrentqueue/moodycamel/"+leaf and row["member"]==d["root"]+"/"+leaf, "not queue header")
            need(re.fullmatch(r"[0-9a-f]{64}",row["sha256"]) is not None and 0<row["bytes"]<=1024*1024, "bad header lock row")
            need(row["member"] not in selected and row["include_path"].casefold() not in total,"duplicate header")
            selected.add(row["member"]); total.add(row["include_path"].casefold())
    return s,h,sha256(a),sha256(b)

class ExactRedirect(urllib.request.HTTPRedirectHandler):
    def __init__(self, allowed: set[str]): self.allowed=allowed
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        need(newurl in self.allowed and newurl.startswith("https://"), "unexpected source redirect")
        return super().redirect_request(req,fp,code,msg,headers,newurl)

def remote(url: str, expected: int, redirects: set[str]) -> bytes:
    need(url.startswith("https://") and 0<expected<=2_000_000, "invalid download scope")
    # No explicit auth/cookies/tokens or mutable external URL. Exact public assets only;
    # the hosted runner network/proxy remains its trusted routing environment.
    opener=urllib.request.build_opener(ExactRedirect(redirects))
    req=urllib.request.Request(url,headers={"User-Agent":"Opti-private-engineering-fixture","Accept-Encoding":"identity"})
    with opener.open(req,timeout=30) as resp:
        need(resp.status==200 and resp.geturl() in ({url}|redirects), "unexpected source response")
        dat=resp.read(expected+1)
    need(len(dat)==expected,"source size mismatch")
    return dat

def reparse(path: pathlib.Path) -> bool:
    return path.is_symlink() or bool(getattr(path.lstat(), "st_file_attributes", 0) & getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0))

def file_bytes(path: pathlib.Path, expected: int) -> bytes:
    need(path.is_file() and not reparse(path) and path.stat().st_size==expected,"missing/nonregular/wrong-size local input")
    return path.read_bytes()

def write_locked(root: pathlib.Path, path: str, data: bytes) -> None:
    p=root.joinpath(*split_path(path));p.parent.mkdir(parents=True,exist_ok=True)
    need(p.resolve().is_relative_to(root.resolve()) and not p.exists(),"input output path conflict")
    with p.open("xb") as f: f.write(data)

def check_source(row: dict, data: bytes) -> None:
    need(len(data)==row["bytes"] and sha256(data)==row["sha256"],f"source hash mismatch: {row['path']}")
    blob=hashlib.sha1(f"blob {len(data)}\0".encode()+data).hexdigest()
    need(blob==row["git_blob"],f"git blob mismatch: {row['path']}")

def hydrate(dest: pathlib.Path, local_source: pathlib.Path|None, local_archives: pathlib.Path|None) -> None:
    s,h,sl,hl=loads();need(not dest.exists(),"destination must be absent")
    dest.mkdir(parents=True,exist_ok=False);source=dest/"upstream";headers=dest/"include";source.mkdir();headers.mkdir()
    def get(row):
        path=row["path"]; url=f"https://raw.githubusercontent.com/{s['repository']}/{PIN}/{urllib.parse.quote(path,safe='/')}"
        data=file_bytes(local_source.joinpath(*split_path(path)),row["bytes"]) if local_source else remote(url,row["bytes"],set())
        check_source(row,data);return path,data
    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        # Sequential writes: multiple downloaded paths can share parents, and no partial verification is treated as complete.
        for path,data in pool.map(get,s["files"]):write_locked(source,path,data)
    for d in h["headers"]:
        repo=d["repository"];ref=d["ref"]
        redirects={f"https://codeload.github.com/{repo}/tar.gz/refs/tags/{ref}",f"https://codeload.github.com/{repo}/tar.gz/{ref}"}
        data=file_bytes(local_archives/d["archive"],d["bytes"]) if local_archives else remote(d["url"],d["bytes"],redirects)
        need(sha256(data)==d["sha256"] and hashlib.sha512(data).hexdigest()==d["sha512"],"archive hash mismatch")
        locked={x["member"]:x for x in d["members"]};seen=set();count=0
        with tarfile.open(fileobj=io.BytesIO(data),mode="r:gz") as t:
            for m in t:
                count+=1;need(count<=20000,"archive member budget")
                if m.name not in locked:continue # no scripts, other source, tests, executables, symlinks or extraction
                row=locked[m.name];need(m.name not in seen and m.isfile() and m.size==row["bytes"],"header member shape")
                f=t.extractfile(m);need(f is not None,"archive header unavailable");raw=f.read(row["bytes"]+1)
                need(len(raw)==row["bytes"] and sha256(raw)==row["sha256"],"header member hash")
                write_locked(headers,row["include_path"],raw);seen.add(m.name)
        need(seen==set(locked),"missing locked archive member")
    verify_tree(dest)
    result={"status":"verified-source-inputs","presentmon_commit":PIN,"presentmon_tree":TREE,"source_lock_sha256":sl,"header_lock_sha256":hl,"source_files":97,"translation_units":32,"headers_and_nested_notices":92,"source_archives":2,"local_fixture_input":bool(local_source),"scripts_executed":False,"native_capture":False}
    data=(json.dumps(result,sort_keys=True,indent=2)+"\n").encode();write_locked(dest,"input-receipt.json",data)
    print(json.dumps(result,sort_keys=True))

def verify_tree(dest: pathlib.Path) -> None:
    s,h,_,_=loads()
    def rows(root, expected, checker):
        need(root.is_dir() and not reparse(root),"missing source input directory")
        entries={p.relative_to(root).as_posix() for p in root.rglob('*') if p.is_file()}
        need(entries==set(expected) and not any(reparse(p) for p in root.rglob('*')),"extra/missing/symlink input")
        for path,row in expected.items():checker(row,file_bytes(root.joinpath(*split_path(path)),row["bytes"]))
    rows(dest/"upstream",{r["path"]:r for r in s["files"]},check_source)
    rows(dest/"include",{r["include_path"]:r for d in h["headers"] for r in d["members"]},lambda row,data:need(sha256(data)==row["sha256"],"header hash mismatch"))

if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__);p.add_argument("destination",type=pathlib.Path);p.add_argument("--verify-existing",action="store_true");p.add_argument("--local-source",type=pathlib.Path);p.add_argument("--local-archives",type=pathlib.Path);args=p.parse_args()
    try:
        dest=args.destination.resolve()
        need(bool(args.local_source)==bool(args.local_archives),"both exact local fixture inputs must be supplied")
        if args.verify_existing:
            need(not args.local_source,"no local override in verification")
            verify_tree(dest);print("locked source/header tree verified")
        else:hydrate(dest,args.local_source,args.local_archives)
    except (Refuse,OSError,ValueError,KeyError,urllib.error.URLError,tarfile.TarError) as e:
        print(f"PRIVATE PRESENTDATA INPUT REFUSED: {type(e).__name__}: {e}",flush=True);raise SystemExit(2)
