"""Downloads the dataset zip once, checks it against the pinned SHA-256 and extracts the workbook."""

import hashlib
import shutil
import urllib.request
import zipfile
from pathlib import Path

WORKBOOK = "online_retail_II.xlsx"


def sha256_of(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as file:
        for block in iter(lambda: file.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def fetch_workbook(url: str, expected_sha256: str, cache_dir: Path) -> Path:
    """Returns the cached workbook, downloading the zip only when the cache lacks a matching copy."""
    cache_dir.mkdir(parents=True, exist_ok=True)
    archive = cache_dir / f"online-retail-ii-{expected_sha256[:12]}.zip"
    if not archive.exists() or sha256_of(archive) != expected_sha256:
        partial = archive.with_suffix(".part")
        with urllib.request.urlopen(url, timeout=120) as response, partial.open("wb") as file:
            shutil.copyfileobj(response, file)
        actual = sha256_of(partial)
        if actual != expected_sha256:
            partial.unlink()
            raise RuntimeError(f"{url} has SHA-256 {actual}, expected {expected_sha256}")
        partial.replace(archive)

    workbook = cache_dir / f"{archive.stem}.xlsx"
    if not workbook.exists():
        partial = workbook.with_suffix(".xlsx.part")
        with zipfile.ZipFile(archive) as zipped, zipped.open(WORKBOOK) as source, partial.open("wb") as target:
            shutil.copyfileobj(source, target)
        partial.replace(workbook)
    return workbook
