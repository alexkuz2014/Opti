#!/usr/bin/env bash
# Build and package a private Windows x64 checkpoint from a committed source tree.
# The resulting executable is not started. A Linux publish is not a Windows runtime test.
set -euo pipefail

root=$(git -C "$(dirname "$0")" rev-parse --show-toplevel)
cd "$root"
out=${1:?"Usage: build/nightly-checkpoint.sh /absolute/path/to/output"}
[[ "$out" == /* ]] || { echo "Use an absolute output path." >&2; exit 2; }
if [[ -n $(git status --porcelain --untracked-files=normal) ]]; then
    echo "Commit the checkpoint first; source archive and binary must match." >&2
    exit 2
fi
command -v dotnet >/dev/null
command -v zip >/dev/null
command -v unzip >/dev/null
command -v sha256sum >/dev/null
command -v python3 >/dev/null
mkdir -p "$out"
out=$(cd "$out" && pwd -P)
[[ "$out/" != "$root/"* ]] || { echo "Keep package output outside the checkout." >&2; exit 2; }
commit=$(git rev-parse HEAD)
short=${commit:0:12}
name=Opti-$short
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT

# Remove only the completion marker from any prior run for this exact commit.
# Artifacts are not eligible for delivery until the new marker exists.
rm -f -- "$out/$name-verified.txt"
sdk=$(dotnet --version)
host_os=$(uname -s)
[[ "$host_os" == Linux ]] || { echo "Use Linux for this checkpoint and its offline CLI test; use Windows CI for native verification." >&2; exit 2; }
version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
[[ -n "$version" ]]
dotnet test tests/Opti.Tests/Opti.Tests.csproj -c Release -m:1 --nologo | tee "$out/$name-tests.txt"
dotnet build src/Opti.Cli/Opti.Cli.csproj -c Release -m:1 --artifacts-path "$stage/cli" --nologo \
    | tee "$out/$name-cli.txt"
cli="$stage/cli/bin/Opti.Cli/release/opti-cli.dll"
[[ -s "$cli" ]]
{
    reported=$(dotnet "$cli" version --offline)
    [[ "$reported" == "Opti $version" ]]
    printf '%s\n' "$reported"
    OPTI_CLI_DLL="$cli" python3 tests/cli_read_only.py 2>&1
    OPTI_CLI_DLL="$cli" python3 tests/cli_frame_csv.py 2>&1
} | tee -a "$out/$name-cli.txt"

dotnet publish src/Opti.App/Opti.App.csproj -c Release -r win-x64 -m:1 \
    -p:EnableWindowsTargeting=true -p:DebugType=none -p:DebugSymbols=false \
    --artifacts-path "$stage/msbuild" -o "$stage/win-x64" --nologo | tee "$out/$name-publish.txt"

[[ -s "$stage/win-x64/Opti.exe" ]]
python3 build/package-notices.py "$stage/msbuild/obj/Opti.App/project.assets.json" "$stage/win-x64/licenses"
cp THIRD-PARTY-NOTICES.md "$stage/win-x64/"
cp docs/windows-first-run.txt "$stage/win-x64/FIRST-RUN.txt"
(
    cd "$stage/win-x64"
    sha256sum Opti.exe > SHA256SUMS.txt
    {
        printf 'Opti %s • Windows x64\nCommit %s\nSDK %s • build host %s\n\n' "$version" "$commit" "$sdk" "$host_os"
        printf '%s\n' 'Это тестовая сборка, без цифровой подписи. Запуск на Windows этой упаковкой не проверяется.' \
          '1. Распакуйте архив и сверьте хеш Opti.exe с SHA256SUMS.txt.' \
          '   В PowerShell: Get-FileHash -LiteralPath .\Opti.exe -Algorithm SHA256' \
          '2. Откройте FIRST-RUN.txt. Первый скрытый тест интерфейса выполняйте только в чистой тестовой VM со снимком.' \
          '   «Только проверить» при обычном запуске не заменяет скрытую проверку и может сохранить локальные данные.' \
          '   Сверьте commit с архивом исходников. Хеш проверяет целостность, не издателя.'
    } > README-build.txt
    zip -q -1 -r "$stage/$name-win-x64.zip" Opti.exe SHA256SUMS.txt README-build.txt FIRST-RUN.txt THIRD-PARTY-NOTICES.md licenses
)
git archive --format=zip --prefix="$name/" --output="$stage/$name-sources.zip" "$commit"
unzip -tq "$stage/$name-win-x64.zip"
unzip -tq "$stage/$name-sources.zip"
unzip -q "$stage/$name-win-x64.zip" -d "$stage/check-extracted"
(cd "$stage/check-extracted" && sha256sum -c SHA256SUMS.txt)
cmp -- docs/windows-first-run.txt "$stage/check-extracted/FIRST-RUN.txt"
# An archive name or checksum alone does not establish agreement between source and executable.
python3 - "$stage/$name-sources.zip" "$stage/check-extracted/Opti.exe" "$version" "$commit" <<'PY_CHECK'
from pathlib import Path
from struct import unpack_from
import sys
import zipfile

source, exe, version, commit = sys.argv[1:]
with zipfile.ZipFile(source) as archive:
    if archive.comment != commit.encode("ascii"):
        raise SystemExit("Source ZIP does not identify this commit.")
data = Path(exe).read_bytes()
pe, = unpack_from("<I", data, 0x3C)
if (data[:2] != b"MZ" or data[pe:pe+4] != b"PE\0\0" or
        unpack_from("<H", data, pe+4)[0] != 0x8664 or
        unpack_from("<H", data, pe+24)[0] != 0x20B or
        unpack_from("<H", data, pe+24+68)[0] != 2):
    raise SystemExit("Expected a Windows GUI PE32+ x64 executable.")
expected = (version + "+" + commit + "\0").encode("utf-16le")
if expected not in data:
    raise SystemExit("EXE version and source revision do not match the checkpoint.")
print(f"Verified Windows GUI x64 package: {version} + {commit}. Not executed.")
PY_CHECK
(
    cd "$stage"
    printf 'Opti %s\nCommit %s\n.NET SDK %s on %s\n' "$version" "$commit" "$sdk" "$host_os"
    printf 'Tests, offline CLI smoke and Windows x64 cross-publish passed. No native Windows run.\n'
    sha256sum "$name-sources.zip" "$name-win-x64.zip"
) > "$stage/$name-verified.txt"
mv -- "$stage/$name-sources.zip" "$stage/$name-win-x64.zip" "$out/"
mv -- "$stage/$name-verified.txt" "$out/"
printf 'Packaged commit %s\n' "$commit"
