#!/usr/bin/env python3
"""Check that the repository layout has not drifted (spec 0001, ADR-0097).

Run from anywhere: python3 tools/check_repo.py [ROOT]

  1. Every AGENTS.md has a sibling CLAUDE.md whose only content is `@AGENTS.md`.
  2. Every .github/instructions/<topic>.instructions.md has a mirror .claude/rules/<topic>.md with the
     same globs and a pointer body, and every mirror has a source.
  3. .claude/skills links to .agents/skills and .cursor/mcp.json to .mcp.json, or are identical copies.
  4. Every skill has a SKILL.md whose `name` equals its folder and whose `description` is set.
  5. .mcp.json, when present, uses the `mcpServers` key and every server has a valid type and target.
  6. The `.md` pages of docs/ are an Open Knowledge Format 0.2 bundle: every page, the glossary and every spec
     carry frontmatter with a `type`, and a `status`, when set, is draft, stable or deprecated; every page is
     listed in the nearest index.md; indexes hold only headings and entries whose local links resolve; the log
     has date headings, newest first, and every entry links a page. Whether a change has a log entry is not
     checked: that needs the diff, and is left to review.
  7. The `.mdx` pages of docs/ are published by the website: every page has a `title` and a `description`,
     and is listed in the `pages` of the meta.json next to it (an index.mdx is its folder's landing page and
     needs no entry; `!name` lists a page that is deliberately kept out of the navigation); every `pages`
     entry resolves to a page or a folder.
  8. ADRs live in docs/decisions, never in docs/adr: the number in the file name is unique and equals the one
     in the `# ADR-NNNN:` heading, and the frontmatter `status` agrees with the `- Status:` line.
  9. Every spec has a status; every spec with `status: stable` (approved) has the required sections in order,
     unique FR and SC numbers and no open clarification.
 10. When the root package.json declares an npm workspace (ADR-0199): every package.json that links a repository
     package with `file:` is a workspace member, no member keeps a package-lock.json of its own, and the root
     package-lock.json resolves every package a member declares to one copy.
 11. No C# file under src/ holds ambient state (an AsyncLocal, a ThreadLocal or a [ThreadStatic] field, ADR-0247) other
     than the values AMBIENT lists, and each of those is directly preceded by a comment that starts with
     `// Ambient state (ADR-0247):` and names its reason. The source text is read with its comments and string
     literals blanked, so prose that names AsyncLocal is not ambient state.
 12. No project under src/ opens its internals to another package (ADR-0305): a grant of InternalsVisibleTo, in a
     project, a props or targets file or in C#, names Elarion.Tests or Elarion.Benchmarks.
 13. Every package of src/, NuGet and npm, has a row on the package page (docs/reference/packages.mdx).
 14. EF Core stays an adapter with a closed list of features (ADR-0303): no project under src/ or samples/ references a
     package or a project whose name contains EntityFrameworkCore, other than the projects EF_CORE lists with a reason,
     and every entry of that list names a project that has such a reference. No other C# file under src/ uses
     IQueryable, Expression<…> or System.Linq.Expressions, source generators aside; comments and strings do not count.
     No C# block of a published page (docs/**/*.mdx) names a DbContext, other than on the pages EF_PAGES lists with a
     reason, and no more of them than a page's number there. Prose may name EF Core and link the adapter's page.

Dependency, build-output, worktree, scratch and raw folders (SKIP below) are never entered.

Standard library only. Exit code 1 on any finding.
"""
import filecmp
import fnmatch
import json
import os
import re
import sys
from pathlib import Path

# Folder names that are never entered, at any depth: dependencies, caches, build output of the .NET projects
# and of the website, the worktrees a harness keeps under .claude/, scratch notes and raw files.
SKIP = {".git", "node_modules", "apm_modules", ".scratch", "raw", "bin", "obj", ".next", "out", "worktrees"}
STATUSES = ("draft", "stable", "deprecated")
SPEC_SECTIONS = ["Intent", "User scenarios", "Requirements", "Success criteria", "Out of scope"]
ENTRY = re.compile(r"^\* \[[^\]]+\]\(([^)]+)\) - \S")
DAY = re.compile(r"^## (\d{4}-\d{2}-\d{2})$", re.M)
# meta.json `pages` entries that name no file: the rest operator, a separator, a link, an extracted folder.
META_SYNTAX = re.compile(r"^(\.\.\..*|---.*---|\[.*\]\(.*\))$")
ADR_STATUS = {"proposed": "draft", "accepted": "stable", "superseded": "deprecated", "deprecated": "deprecated"}
# The ambient state ADR-0247 keeps: file under the repository root -> the field that holds it. A third needs a decision
# record that shows the three conditions of ADR-0247 and what was tried instead.
AMBIENT = {
    "src/Elarion.Messaging.InMemory/EventDispatchPump.cs": "DeliveryFlow",
    "src/Elarion.Connections/ClientConnectionRegistry.cs": "CurrentNotification",
}
AMBIENT_MARK = "// Ambient state (ADR-0247):"
AMBIENT_STATE = re.compile(r"\b(?:AsyncLocal|ThreadLocal)\s*<|\[\s*(?:(?:global::)?System\.)?ThreadStatic(?:Attribute)?\s*[\](,]")
# The projects ADR-0303 lets reference EF Core or a package of its adapter: name -> why. An entry goes when its project no
# longer has such a reference; a new one is an extension of the adapter and needs a decision record.
EF_CORE = {
    "Elarion.EntityFrameworkCore": "the adapter: model conventions, tenant scoping, protected columns, pages, rules",
    "Elarion.EntityFrameworkCore.UnitOfWork": "the adapter: a context on the SQL session, row locks on an entity",
    "Elarion.Authorization.EntityFrameworkCore": "the adapter: row rules over entities",
    "Elarion.Migrations.EntityFrameworkCore": "the adapter: EF Core migrations as steps of the plan, the way off them",
    "Elarion.EntityFrameworkCore.BulkOperations": "the bulk verbs, which need nothing of Elarion",
}
EF_REFERENCE = re.compile(r"<(?:Package|Project)Reference\b[^>]*?\bInclude\s*=\s*\"([^\"]*EntityFrameworkCore[^\"]*)\"", re.I)
# LINQ over a data source, which only the adapter offers. Generators may name it: they read what applications write.
LINQ = re.compile(r"\bIQueryable\b|\bExpression\s*<|\bSystem\s*\.\s*Linq\s*\.\s*Expressions\b")
# The published pages whose C# blocks may show a DbContext: page under docs/ -> how many blocks (None: any number), and why.
# Every other page shows the SQL session only.
EF_PAGES = {
    "capabilities/entity-framework.mdx": (None, "the adapter's page"),
    "capabilities/moving-from-ef-core.mdx": (None, "the way off EF Core"),
    "capabilities/row-rules-on-ef-core.mdx": (None, "a feature only the adapter has"),
    "capabilities/bulk-operations.mdx": (None, "a feature only the adapter has"),
    "concepts/rules.mdx": (None, "a feature only the adapter has"),
    "capabilities/migrations.mdx": (None, "EF Core migrations as steps, and the test that compares a model with the schema"),
    "capabilities/protected-columns.mdx": (1, "a key ring in Microsoft's own context"),
    "capabilities/sql-mapping.mdx": (1, "the benchmark against EF Core"),
}
CSHARP_BLOCK = re.compile(r"^[ \t]*```(?:csharp|cs|c#)\b[^\n]*\n(.*?)^[ \t]*```", re.S | re.M | re.I)
EF_RECORD = "EF Core is an adapter with a closed list of features (ADR-0303), and an extension needs a decision record"

# Who may use the internals of a package: its tests and its benchmarks (ADR-0305).
INTERNALS_FRIENDS = ("Elarion.Tests", "Elarion.Benchmarks")
INTERNALS_GRANT = re.compile(r"""<InternalsVisibleTo\s[^>]*?\bInclude\s*=\s*["']([^"']*)["']""")
INTERNALS_ATTRIBUTE = re.compile(r"\bInternalsVisibleTo(?:Attribute)?\s*\(")
PACKAGE_PAGE = "docs/reference/packages.mdx"


def frontmatter(path: Path) -> tuple[dict[str, object], str]:
    """Parse the YAML subset used here: scalars, flow maps kept as strings, dash lists. Returns (fields, body)."""
    text = path.read_text(encoding="utf-8")
    if not text.startswith("---\n"):
        return {}, text
    head, _, body = text[4:].partition("\n---\n")
    fields: dict[str, object] = {}
    key = None
    for line in head.splitlines():
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        if line.startswith("  - ") and key:
            items = fields.setdefault(key, [])
            if isinstance(items, list):
                items.append(line[4:].strip().strip("\"'"))
        else:
            key, _, value = line.partition(":")
            key, value = key.strip(), value.split(" #")[0].strip()
            fields[key] = value.strip("\"'") if value else []
    return fields, body


def walk(root: Path, pattern: str):
    """Yield the files under root whose name matches pattern, without entering a SKIP folder or a symlink."""
    for folder, dirs, files in os.walk(root):
        dirs[:] = sorted(d for d in dirs if d not in SKIP)
        for name in sorted(files):
            if fnmatch.fnmatchcase(name, pattern):
                yield Path(folder) / name


def code_only(text: str) -> str:
    """C# source with its comments and string and character literals blanked, its line breaks kept."""
    out: list[str] = []
    i, n = 0, len(text)

    def blank(end: int) -> None:
        out.append("".join(c if c == "\n" else " " for c in text[i:end]))

    while i < n:
        c = text[i]
        if text.startswith("//", i):
            end = text.find("\n", i)
            end = n if end < 0 else end
        elif text.startswith("/*", i):
            end = text.find("*/", i + 2)
            end = n if end < 0 else end + 2
        elif (quote := re.match(r'[$@]*("{3,})', text[i:])) is not None:
            # A raw string literal ends at the first run of as many quotes as it opened with.
            end = text.find(quote[1], i + quote.end())
            end = n if end < 0 else end + len(quote[1])
        elif (verbatim := re.match(r'(?:\$@|@\$|@)"', text[i:])) is not None:
            end = i + verbatim.end()
            while end < n and not (text[end] == '"' and not text.startswith('""', end)):
                end += 2 if text.startswith('""', end) else 1
            end += 1
        elif c == '"' or (c == "$" and text.startswith('$"', i)) or c == "'":
            close = "'" if c == "'" else '"'
            end = i + (2 if c == "$" else 1)
            while end < n and text[end] not in (close, "\n"):
                end += 2 if text[end] == "\\" else 1
            end += 1
        else:
            out.append(c)
            i += 1
            continue
        blank(min(end, n))
        i = min(end, n)
    return "".join(out)


def project_friends(text: str) -> list[str]:
    """The assemblies an MSBuild file opens its project's internals to."""
    items = INTERNALS_GRANT.findall(re.sub(r"<!--.*?-->", "", text, flags=re.S))
    return [name.strip() for item in items for name in item.split(";") if name.strip()]


def cs_friends(text: str) -> list[str]:
    """The assemblies a C# file opens its assembly's internals to; blanking keeps the offsets of the source."""
    friends = []
    for grant in INTERNALS_ATTRIBUTE.finditer(code_only(text)):
        literal = re.match(r'\s*"([^"]*)"', text[grant.end():])
        friends.append(literal[1] if literal else "an assembly whose name is not written out")
    return friends


def globs(value: object) -> set[str]:
    if isinstance(value, list):
        return {g.strip() for g in value}
    return {g.strip() for g in str(value).split(",") if g.strip()}


def same_tree(a: Path, b: Path) -> bool:
    if a.is_file() and b.is_file():
        return filecmp.cmp(a, b, shallow=False)
    if a.is_dir() and b.is_dir():
        cmp = filecmp.dircmp(a, b)
        return not (cmp.left_only or cmp.right_only or cmp.diff_files)
    return False


class Checker:
    def __init__(self, root: Path):
        self.root = root.resolve()
        self.findings: list[str] = []

    def rel(self, path: Path) -> str:
        return path.relative_to(self.root).as_posix()

    def fail(self, path: Path, msg: str) -> None:
        self.findings.append(f"{self.rel(path)}: {msg}")

    def routers(self) -> None:
        for agents in walk(self.root, "AGENTS.md"):
            claude = agents.with_name("CLAUDE.md")
            if not claude.exists():
                self.fail(agents, "no CLAUDE.md router next to it; create one containing only `@AGENTS.md`")
                continue
            lines = [l.strip() for l in claude.read_text(encoding="utf-8").splitlines() if l.strip()]
            if lines != ["@AGENTS.md"]:
                self.fail(claude, "must contain only `@AGENTS.md`; content of its own stops Claude Code from reading AGENTS.md. Move it into AGENTS.md")

    def mirrors(self) -> None:
        src_dir = self.root / ".github" / "instructions"
        mirror_dir = self.root / ".claude" / "rules"
        for src in sorted(src_dir.glob("*.instructions.md")) if src_dir.is_dir() else []:
            topic = src.name.removesuffix(".instructions.md")
            mirror = mirror_dir / f"{topic}.md"
            if not mirror.exists():
                self.fail(src, f"no mirror at .claude/rules/{topic}.md")
                continue
            sf, _ = frontmatter(src)
            mf, body = frontmatter(mirror)
            if globs(sf.get("applyTo", "")) != globs(mf.get("paths", "")):
                self.fail(mirror, f"paths {sorted(globs(mf.get('paths', '')))} differ from applyTo {sorted(globs(sf.get('applyTo', '')))} in {src.name}")
            if src.name not in body:
                self.fail(mirror, f"body must point at {src.name} instead of repeating it")
            elif len(body.split()) > 60:
                self.fail(mirror, f"body has {len(body.split())} words; a mirror is a pointer, not a copy")
        for mirror in sorted(mirror_dir.glob("*.md")) if mirror_dir.is_dir() else []:
            if not (src_dir / f"{mirror.stem}.instructions.md").exists():
                self.fail(mirror, "no source in .github/instructions; write the rule there and mirror it here")

    def link(self, link: Path, target: Path) -> None:
        if link.is_symlink():
            if link.resolve() != target.resolve():
                self.fail(link, f"symlink points to {link.resolve()}, expected {self.rel(target)}")
        elif link.exists():
            if not same_tree(link, target):
                self.fail(link, f"is a copy that differs from {self.rel(target)}; replace it with a symlink")
        else:
            self.findings.append(f"{self.rel(link)}: missing; create a symlink to {self.rel(target)}")

    def skills(self) -> None:
        skills = self.root / ".agents" / "skills"
        if not skills.is_dir():
            self.findings.append(".agents/skills: missing")
            return
        self.link(self.root / ".claude" / "skills", skills)
        for folder in sorted(p for p in skills.iterdir() if p.is_dir()):
            skill = folder / "SKILL.md"
            if not skill.exists():
                self.fail(folder, "no SKILL.md")
                continue
            f, _ = frontmatter(skill)
            if f.get("name") != folder.name:
                self.fail(skill, f"name {f.get('name')!r} must equal the folder name {folder.name!r}")
            if not re.fullmatch(r"[a-z0-9]+(-[a-z0-9]+)*", folder.name):
                self.fail(folder, "folder name must be lowercase letters, digits and single hyphens")
            if not str(f.get("description", "")).strip():
                self.fail(skill, "description is required; it is how a harness decides to load the skill")

    def mcp(self) -> None:
        mcp = self.root / ".mcp.json"
        if not mcp.exists():
            return
        try:
            servers = json.loads(mcp.read_text(encoding="utf-8")).get("mcpServers")
        except json.JSONDecodeError as e:
            self.fail(mcp, f"invalid JSON ({e})")
            return
        if not isinstance(servers, dict):
            self.fail(mcp, "top-level key must be `mcpServers`; VS Code's `servers` is not read by Claude Code or Copilot CLI")
            return
        for name, server in servers.items():
            kind = server.get("type")
            if kind not in {"stdio", "http", "sse"}:
                self.fail(mcp, f"server {name}: type must be stdio, http or sse (found {kind!r})")
            elif kind == "stdio" and not server.get("command"):
                self.fail(mcp, f"server {name}: a stdio server needs a command")
            elif kind != "stdio" and not server.get("url"):
                self.fail(mcp, f"server {name}: an {kind} server needs a url")
        self.link(self.root / ".cursor" / "mcp.json", mcp)

    def bundle(self) -> None:
        docs = self.root / "docs"
        if not (docs / "index.md").exists():
            self.findings.append("docs/index.md: missing; it is the map of the knowledge bundle")
            return
        pages = [p for p in walk(docs, "*.md") if p.name not in {"index.md", "log.md"}]
        for page in pages + list(walk(self.root / "specs", "*.md")) + [self.root / "GLOSSARY.md"]:
            if not page.exists():
                continue
            fm, _ = frontmatter(page)
            if not str(fm.get("type", "")).strip():
                self.fail(page, "no OKF frontmatter with a `type`; see docs/guide.md")
            if "status" in fm and fm["status"] not in STATUSES:
                self.fail(page, f"status {fm['status']!r} is not one of {', '.join(STATUSES)} (OKF 0.2)")
        for index in walk(docs, "index.md"):
            self.index(index, docs)
        for page in pages:
            index = next(d / "index.md" for d in page.parents if (d / "index.md").exists())
            target = page.relative_to(index.parent).as_posix()
            if f"]({target})" not in index.read_text(encoding="utf-8"):
                self.fail(page, f"not listed in {self.rel(index)}; a page the index does not list does not exist for an agent")
        self.log(docs / "log.md")

    def index(self, index: Path, docs: Path) -> None:
        fm, body = frontmatter(index)
        allowed = {"okf_version"} if index.parent == docs else set()
        if set(fm) - allowed:
            self.fail(index, f"an index carries no frontmatter{' except okf_version' if allowed else ''} (OKF 0.2 section 8)")
        for line in body.splitlines():
            if not line.strip() or line.startswith("#"):
                continue
            entry = ENTRY.match(line)
            if not entry:
                self.fail(index, f"holds only headings and `* [Title](path) - description` entries (OKF 0.2 section 8), found: {line[:50]}")
            elif "://" not in entry[1] and not (index.parent / entry[1].split("#")[0]).exists():
                self.fail(index, f"entry links to {entry[1]}, which does not exist")

    def log(self, log: Path) -> None:
        if not log.exists():
            self.findings.append("docs/log.md: missing")
            return
        text = log.read_text(encoding="utf-8")
        days = DAY.findall(text)
        if not days:
            self.fail(log, "no `## YYYY-MM-DD` date headings")
        elif days != sorted(days, reverse=True) or len(days) != len(set(days)):
            self.fail(log, "date headings must be unique and newest first (OKF 0.2 section 9); add entries with tools/log_add.py")
        unlinked = [l for l in text.splitlines() if l.startswith("* ") and "](" not in l]
        if unlinked:
            self.fail(log, f"{len(unlinked)} entries link no page, first: {unlinked[0][:60]}")

    def site(self) -> None:
        docs = self.root / "docs"
        metas: dict[Path, list[str] | None] = {}

        def listed(folder: Path) -> list[str] | None:
            if folder not in metas:
                meta = folder / "meta.json"
                try:
                    pages = json.loads(meta.read_text(encoding="utf-8")).get("pages") if meta.exists() else None
                except json.JSONDecodeError as e:
                    self.fail(meta, f"invalid JSON ({e})")
                    pages = None
                metas[folder] = [str(p) for p in pages] if isinstance(pages, list) else None
            return metas[folder]

        def entry(folder: Path, name: str, what: str, path: Path) -> None:
            pages = listed(folder)
            if pages is None:
                self.fail(path, f"{self.rel(folder / 'meta.json')} is missing or has no `pages`; the website's navigation is built from it")
            elif name not in pages and f"!{name}" not in pages and "..." not in pages:
                self.fail(path, f"{what} not listed in {self.rel(folder / 'meta.json')}; add \"{name}\" to `pages`, or \"!{name}\" to keep it out of the navigation on purpose")

        folders = set()
        for page in walk(docs, "*.mdx"):
            fm, _ = frontmatter(page)
            for key in ("title", "description"):
                if not str(fm.get(key, "")).strip():
                    self.fail(page, f"no `{key}` in its frontmatter; the website and its search need it")
            folders.update(d for d in page.parents if docs in d.parents)
            if page.name != "index.mdx" or page.parent == docs:
                entry(page.parent, page.stem, "page", page)
        for folder in sorted(folders):
            entry(folder.parent, folder.name, "folder", folder)
        for folder, pages in sorted(metas.items()):
            for name in pages or []:
                target = name.removeprefix("!")
                if not META_SYNTAX.match(name) and not (folder / f"{target}.mdx").exists() and not (folder / target).is_dir():
                    self.fail(folder / "meta.json", f"`pages` lists {name!r}, which is neither a page nor a folder next to it")

    def decisions(self) -> None:
        if (self.root / "docs" / "adr").exists():
            self.findings.append("docs/adr: ADRs live in docs/decisions; move the record there and give it the format of docs/decisions/README.md")
        folder = self.root / "docs" / "decisions"
        seen: dict[str, Path] = {}
        for adr in sorted(folder.glob("[0-9][0-9][0-9][0-9]-*.md")) if folder.is_dir() else []:
            number = adr.name[:4]
            if number in seen:
                self.fail(adr, f"number {number} is already used by {seen[number].name}; take the next free number and never reuse one")
            seen.setdefault(number, adr)
            fm, body = frontmatter(adr)
            heading = re.search(r"^# ADR-(\d{4}):", body, flags=re.M)
            if not heading or heading[1] != number:
                self.fail(adr, f"heading must be `# ADR-{number}: <title>`, with the number of the file name")
            word = re.search(r"^- Status: (\w+)", body, flags=re.M)
            expected = ADR_STATUS.get(word[1].lower()) if word else None
            if expected is None:
                self.fail(adr, "no `- Status:` line starting with Proposed, Accepted, Superseded or Deprecated (docs/decisions/README.md)")
            elif fm.get("status") != expected:
                self.fail(adr, f"`- Status: {word[1]}` needs frontmatter `status: {expected}`, found {fm.get('status')!r}")
            elif word[1].lower() == "superseded" and not fm.get("superseded_by"):
                self.fail(adr, "a superseded ADR names its successor in frontmatter: `superseded_by: NNNN`")

    def specs(self) -> None:
        for spec in walk(self.root / "specs", "[0-9][0-9][0-9][0-9]-*.md"):
            if spec.name.endswith(".plan.md"):
                continue
            fm, body = frontmatter(spec)
            if "status" not in fm:
                self.fail(spec, "no status; a spec is `draft` until it is approved, then `stable`")
            if fm.get("status") != "stable":
                continue
            headings = re.findall(r"^## (.+?)\s*$", body, flags=re.M)
            present = [h for h in headings if h in SPEC_SECTIONS]
            for section in SPEC_SECTIONS:
                if section not in headings:
                    self.fail(spec, f"missing section `## {section}` (specs/README.md)")
            if present != [s for s in SPEC_SECTIONS if s in present]:
                self.fail(spec, f"sections out of order; expected {', '.join(SPEC_SECTIONS)}")
            for prefix in ("FR", "SC"):
                ids = re.findall(rf"^\s*[-*] ({prefix}-\d{{3}}):", body, flags=re.M)
                dupes = sorted({i for i in ids if ids.count(i) > 1})
                if dupes:
                    self.fail(spec, f"duplicated {prefix} numbers {', '.join(dupes)}; number them uniquely and never reuse one")
            if "[NEEDS CLARIFICATION" in body:
                self.fail(spec, "an approved spec has an open [NEEDS CLARIFICATION]; resolve it or set status: draft")

    def ambient(self) -> None:
        for source in walk(self.root / "src", "*.cs"):
            rel = self.rel(source)
            text = source.read_text(encoding="utf-8")
            if not AMBIENT_STATE.search(text):
                continue
            lines = text.splitlines()
            code = code_only(text).splitlines()
            for number, line in enumerate(code, start=1):
                if not AMBIENT_STATE.search(line):
                    continue
                field = AMBIENT.get(rel)
                # The declaration: its line, and the next one for a [ThreadStatic] that stands on a line of its own.
                attribute = AMBIENT_STATE.search(line)[0].startswith("[")
                declaration = line + " " + (code[number] if attribute and number < len(code) else "")
                if field is None or not re.search(rf"\b{re.escape(field)}\b", declaration):
                    self.fail(source, f"line {number} holds ambient state (an AsyncLocal, a ThreadLocal or a [ThreadStatic] "
                                      "field), which ADR-0247 does not keep: pass the value as a parameter, as a field of an "
                                      "object the code holds or a scoped service; a third value needs a decision record and an "
                                      "entry in the list of tools/check_repo.py")
                    continue
                above = number - 2
                while above >= 0 and lines[above].lstrip().startswith("[") and "//" not in lines[above]:
                    above -= 1
                first = above
                while first >= 0 and lines[first].lstrip().startswith("//"):
                    first -= 1
                comment = lines[first + 1].strip() if first + 1 <= above else ""
                if not comment.startswith(AMBIENT_MARK) or not comment.removeprefix(AMBIENT_MARK).strip():
                    self.fail(source, f"line {number}: the ambient state {field} is not directly preceded by a comment that "
                                      f"starts with `{AMBIENT_MARK}` and names its reason (ADR-0247)")

    def internals(self) -> None:
        for pattern in ("*.csproj", "*.props", "*.targets", "*.cs"):
            for source in walk(self.root / "src", pattern):
                text = source.read_text(encoding="utf-8")
                if "InternalsVisibleTo" not in text:
                    continue
                folder = source.relative_to(self.root / "src").parts[0]
                for friend in cs_friends(text) if pattern == "*.cs" else project_friends(text):
                    # The public key of a strong-named friend is not part of its name.
                    name = friend.partition(",")[0].strip()
                    if name not in INTERNALS_FRIENDS:
                        self.fail(source, f"opens the internals of {folder} to {name}, which ADR-0305 does not allow: make public "
                                          "what the other package needs, move the code to the package that needs it, or compile "
                                          "it into both from src/Shared")

    def packages(self) -> None:
        names = {}
        for folder in sorted(p for p in (self.root / "src").glob("*") if p.is_dir()):
            project = folder / f"{folder.name}.csproj"
            if project.exists() and not re.search(r"<IsPackable>\s*false\s*</IsPackable>", project.read_text(encoding="utf-8")):
                names[folder.name] = project
            manifest = folder / "package.json"
            if manifest.exists():
                fields = json.loads(manifest.read_text(encoding="utf-8"))
                if not fields.get("private"):
                    names[fields["name"]] = manifest
        page = self.root / PACKAGE_PAGE
        rows = set(re.findall(r"^\|\s*`([^`]+)`\s*\|", page.read_text(encoding="utf-8"), re.M)) if page.exists() else set()
        for name, source in names.items():
            if name not in rows:
                self.fail(source, f"{name} has no row on the package page ({PACKAGE_PAGE}), which names every package and who adds it")

    def ef_core(self) -> None:
        found: set[str] = set()
        for folder in ("src", "samples"):
            for project in walk(self.root / folder, "*.csproj"):
                text = re.sub(r"<!--.*?-->", "", project.read_text(encoding="utf-8"), flags=re.S)
                # A project's own generator is referenced by its path; the name of the file is what counts.
                references = sorted({re.split(r"[\\/]", include)[-1].removesuffix(".csproj") for include in EF_REFERENCE.findall(text)})
                if not references:
                    continue
                if folder == "src" and project.stem in EF_CORE:
                    found.add(project.stem)
                    continue
                self.fail(project, f"references {', '.join(references)}: {EF_RECORD} and an entry in EF_CORE of "
                                   "tools/check_repo.py; work on the SQL session (Elarion.Sql) instead")
        for name in sorted(EF_CORE.keys() - found):
            self.fail(self.root / "tools" / "check_repo.py", f"EF_CORE lists {name}, which no longer references EF Core or its "
                                                             "adapter; delete the entry, the list only gets shorter (ADR-0303)")
        for source in walk(self.root / "src", "*.cs"):
            project = source.relative_to(self.root / "src").parts[0]
            if project in EF_CORE or ".Generators" in project:
                continue
            text = source.read_text(encoding="utf-8")
            if not LINQ.search(text):
                continue
            for number, line in enumerate(code_only(text).splitlines(), start=1):
                if used := LINQ.search(line):
                    self.fail(source, f"line {number} uses {re.sub(r'[ <]', '', used[0])}: a query over LINQ belongs to "
                                      f"the adapter (Elarion.EntityFrameworkCore). {EF_RECORD}; work on the SQL session "
                                      "(Elarion.Sql) instead")
                    break
        for page in walk(self.root / "docs", "*.mdx"):
            text = page.read_text(encoding="utf-8")
            lines = [text.count("\n", 0, block.start()) + 1 for block in CSHARP_BLOCK.finditer(text) if "DbContext" in block[1]]
            allowed, _ = EF_PAGES.get(page.relative_to(self.root / "docs").as_posix(), (0, ""))
            if allowed is not None and len(lines) > allowed:
                self.fail(page, f"line {lines[allowed]} shows a DbContext: a page shows the SQL session (Elarion.Sql), and prose links "
                                "/docs/capabilities/entity-framework; EF_PAGES of tools/check_repo.py lists the exceptions (ADR-0303)")

    def inside(self, path: Path) -> bool:
        return path.resolve().is_relative_to(self.root.resolve())

    def workspace(self) -> None:
        manifest = self.root / "package.json"
        if not manifest.exists():
            return
        patterns = json.loads(manifest.read_text(encoding="utf-8")).get("workspaces") or []
        members = {m.resolve() for pattern in patterns for m in self.root.glob(pattern) if (m / "package.json").exists()}
        declared: set[str] = set()
        for package in walk(self.root, "package.json"):
            if package == manifest:
                continue
            fields = json.loads(package.read_text(encoding="utf-8"))
            if package.parent.resolve() in members:
                for key in ("dependencies", "devDependencies", "peerDependencies"):
                    declared.update(fields.get(key) or {})
                if (package.parent / "package-lock.json").exists():
                    self.fail(package.parent / "package-lock.json", "a workspace member keeps no lockfile of its own; delete it and install at the repository root (`npm install`)")
                continue
            links = sorted(name for key in ("dependencies", "devDependencies")
                           for name, spec in (fields.get(key) or {}).items()
                           if str(spec).startswith("file:") and self.inside(package.parent / str(spec)[5:]))
            if links:
                self.fail(package, f"links {', '.join(links)} with file: outside the npm workspace; add its folder to `workspaces` in the root package.json, or it resolves its own copy of every shared dependency")
        lock = self.root / "package-lock.json"
        if not lock.exists():
            if members:
                self.fail(lock, "missing; the npm workspace has one lockfile, at the repository root (`npm install` there)")
            return
        copies: dict[str, list[str]] = {}
        for path in json.loads(lock.read_text(encoding="utf-8")).get("packages", {}):
            if "node_modules/" in path:
                copies.setdefault(path.rsplit("node_modules/", 1)[1], []).append(path)
        for name in sorted(declared):
            if len(copies.get(name, [])) > 1:
                self.fail(lock, f"resolves {name} to {len(copies[name])} copies ({', '.join(copies[name])}); align its version ranges in the workspace's package.json files so that one copy satisfies them all")

    def run(self) -> list[str]:
        for step in (self.routers, self.mirrors, self.skills, self.mcp, self.bundle, self.site, self.decisions, self.specs,
                     self.workspace, self.ambient, self.internals, self.packages, self.ef_core):
            step()
        return self.findings


def check(root: Path) -> list[str]:
    """Return every finding for the repository at root; empty when it is consistent."""
    return Checker(root).run()


def main() -> int:
    root = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parent.parent
    findings = check(root)
    if findings:
        print(f"repository drift, {len(findings)} findings:")
        for f in findings:
            print(f"  - {f}")
        return 1
    print("repository consistent")
    return 0


if __name__ == "__main__":
    sys.exit(main())
