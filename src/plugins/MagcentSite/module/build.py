#!/usr/bin/env python3
"""Build magcent-site.zip. Usage: build.py <file with the key> <output zip>.

The key is a secret shared with the site plugin (key.txt there). It goes into the archive,
so neither the key file nor the archive belongs in git.
"""
import pathlib
import subprocess
import sys
import tempfile
import zipfile

here = pathlib.Path(__file__).resolve().parent
key = pathlib.Path(sys.argv[1]).read_text(encoding='utf-8').strip()
if len(key) < 32:
    sys.exit('the key must be at least 32 characters')

with tempfile.TemporaryDirectory() as out:
    subprocess.run(['dotnet', 'publish', str(here / 'Gml.Plugin.MagcentSite.csproj'), '-c', 'Release', '-o', out],
                   check=True)
    with zipfile.ZipFile(sys.argv[2], 'w', zipfile.ZIP_DEFLATED) as archive:
        archive.write(here / 'product.json', 'product.json')
        archive.write(here / 'main.js', 'frontend/main.js')
        archive.write(pathlib.Path(out) / 'Gml.Plugin.MagcentSite.dll', 'backend/Gml.Plugin.MagcentSite.dll')
        archive.writestr('backend/key.txt', key)
print('ready:', sys.argv[2])
