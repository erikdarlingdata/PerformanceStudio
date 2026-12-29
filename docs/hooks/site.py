"""MkDocs hook: adds pages from outside docs/, builds the nav and rewrites repo links."""

import logging
import posixpath
import re
import subprocess
from pathlib import Path, PurePosixPath
from urllib.parse import unquote

from mkdocs.structure.files import File

log = logging.getLogger("mkdocs.hooks.site")

ROOT = Path(__file__).resolve().parents[2]
GITHUB = "https://github.com/erikdarlingdata/PerformanceStudio"
RAW = "https://raw.githubusercontent.com/erikdarlingdata/PerformanceStudio/main"
IMAGES = (".png", ".jpg", ".jpeg", ".gif", ".svg", ".webp")

# Site page: (repo source, nav title). Pages from docs/ go in the nav after Home.
VIRTUAL = {
    "index.md": ("README.md", "Home"),
    "security.md": ("SECURITY.md", "Security"),
    "contributing.md": ("CONTRIBUTING.md", "Contributing"),
}

# Code blocks and code spans match first, so a link inside one stays as written.
LINK = re.compile(
    r"""
      ^[ ]*(?P<fence>`{3,}|~{3,}).*?^[ ]*(?P=fence)[`~]*[ ]*$
    | (?<!`)(?P<ticks>`+)(?!`)(?:(?!\n[ ]*\n).)+?(?<!`)(?P=ticks)(?!`)
    | (?P<inline>\]\()(?P<inline_url>[^)\s]+)(?=[)\s])
    | (?P<ref>^[ ]{0,3}\[[^\]\n]+\]:[ ]+)(?P<ref_url>\S+)
    | (?P<attr>\b(?:src|href)=")(?P<attr_url>[^"]+)
    """,
    re.M | re.S | re.X,
)

tracked = set()
folders = set()


def source_of(src_uri):
    return VIRTUAL[src_uri][0] if src_uri in VIRTUAL else f"docs/{src_uri}"


def on_config(config):
    # git's list is case-exact on every OS, unlike a file system check.
    listing = subprocess.run(
        ["git", "ls-files", "-z"], cwd=ROOT, check=True, capture_output=True
    ).stdout.decode("utf-8")
    tracked.update(filter(None, listing.split("\0")))
    for path in tracked:
        folders.update(str(parent) for parent in PurePosixPath(path).parents)

    home, *others = [{title: uri} for uri, (_, title) in VIRTUAL.items()]
    docs = sorted(p[len("docs/"):] for p in tracked if p.startswith("docs/") and p.endswith(".md"))
    config.nav = [home, *docs, *others]
    return config


def on_files(files, config):
    for src_uri, (source, _) in VIRTUAL.items():
        files.append(File.generated(config, src_uri, abs_src_path=str(ROOT / source)))
    return files


def on_page_markdown(markdown, page, config, files):
    source = source_of(page.file.src_uri)
    page.edit_url = f"{GITHUB}/edit/dev/{source}"
    pages = {source_of(f.src_uri): f for f in files.documentation_pages()}

    def replace(match):
        for kind in ("inline", "ref", "attr"):
            if match[kind]:
                url = resolve(match[f"{kind}_url"], source, page.file, pages, kind == "attr")
                return match[kind] + url
        return match[0]

    return LINK.sub(replace, markdown)


def resolve(url, source, file, pages, is_html):
    if url.startswith(("#", "/")) or re.match(r"[a-zA-Z][a-zA-Z0-9+.-]*:", url):
        return url
    path, hash_mark, anchor = url.partition("#")
    suffix = hash_mark + anchor
    target = posixpath.normpath(posixpath.join(posixpath.dirname(source), path))
    name = unquote(target)
    if name in pages:
        if is_html:  # MkDocs does not convert paths inside raw HTML.
            return pages[name].url_relative_to(file) + suffix
        start = posixpath.dirname(file.src_uri) or "."
        return posixpath.relpath(pages[name].src_uri, start) + suffix
    if name in tracked:
        if name.lower().endswith(IMAGES):
            return f"{RAW}/{target}"
        return f"{GITHUB}/blob/main/{target}{suffix}"
    if name in folders:
        return f"{GITHUB}/tree/main/{target}{suffix}"
    log.warning("%s links to '%s', which is not in the repository", source, url)
    return url
