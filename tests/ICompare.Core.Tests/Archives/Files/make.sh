#!/bin/bash
# Makes the archives in this folder. Needs 7-Zip 23 or later and Info-ZIP's zip.
set -e
out=$(cd "$(dirname "$0")" && pwd)
work=$(mktemp -d)
cd "$work"
mkdir -p files/docs files/empty more
for i in 1 2 3; do yes "This is page $i." | head -n 40 > "files/docs/page$i.txt"; done
yes "Names" | head -n 20 > "files/docs/ünïcödé.txt"
printf '\xE8\x10\x00\x00\x00\xE9\x20\x00\x00\x00code%.0s' {1..40} > files/program.bin
: > files/empty.txt
echo "Added later" > more/later.txt
ln -s docs/page1.txt more/link
find . -exec touch -h -d '2026-05-01T12:00:01.1234567Z' {} +

cd files
add() { 7z a -bd -y "$@" . > /dev/null; }
add "$out/solid.7z"
add -ms=off "$out/separate.7z"
add -m0=ppmd "$out/ppmd.7z"
add -m0=BCJ2 -m1=LZMA -m2=LZMA -m3=LZMA -mb0:1 -mb0s1:2 -mb0s2:3 "$out/bcj2.7z"
add -m0=deflate64 "$out/unknown.7z"
add -psecret "$out/locked.7z"
add -psecret -mhe=on "$out/hidden.7z"
cp "$out/solid.7z" "$out/blocks.7z"
(cd ../more && 7z a -bd -y "$out/blocks.7z" later.txt > /dev/null)
for method in Copy Deflate Deflate64 BZip2 LZMA PPMd; do add -tzip -mm=$method "$out/$method.zip"; done
add -tzip -psecret "$out/locked.zip"
add -tzip -psecret -mem=AES256 "$out/aes.zip"
(cd ../more && zip -q -y "$out/link.zip" link later.txt)

# Some files with mistakes.
mkdir -p ../web/sub
cd ../web
printf '{\n  "name": "shop"\n  "size": 3\n}\n' > broken.json
printf '{"name": "shop"}\n' > good.json
printf '<a>\n  <b>\n</a>\n' > sub/broken.xml
printf 'no code {\n' > readme.txt
add "$out/broken.7z"
add -tzip "$out/broken.zip"
