"""Acceptance tests for spec 0001, one per scenario, named after it.

Each test builds a minimal conforming repository in a temporary folder, breaks one thing, and runs the
check. The fixture does not depend on this repository's own pages, so they can be replaced freely.
"""
import json
import os
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent.parent))

from check_repo import EF_CORE, EF_PAGES, check  # noqa: E402

PAGE = "---\ntype: {type}\ntitle: \"{title}\"\ndescription: \"{title}.\"\nstatus: stable\n---\n# {title}\n"
ADR = "---\ntype: Architecture Decision Record\ntitle: \"ADR-{number}: One\"\nstatus: {status}\n---\n# ADR-{number}: One\n\n- Status: {word}\n- Date: 2026-01-01\n\n## Context\n"
MDX = "---\ntitle: {title}\ndescription: What {title} is.\n---\n\nText.\n"
SPEC = """---
type: Specification
status: {status}
---
# Spec 0001: example

## Intent

Something useful.

## User scenarios

### One (P1)

- Given a, when b, then c.

## Requirements

- FR-001: The system MUST do a.
- FR-002: The system MUST do b.

## Success criteria

- SC-001: Every scenario has a test.

## Out of scope

Nothing.
"""
PUMP = """namespace Elarion.Messaging.InMemory;

internal sealed class EventDispatchPump {
    // Ambient state (ADR-0247): whether a publish comes from the flow that reads the channel, which must not wait for
    // room in it.
    private static readonly AsyncLocal<EventDispatchPump?> DeliveryFlow = new();
}
"""
REGISTRY = """namespace Elarion.Connections;

internal sealed class ClientConnectionRegistry {
    // Ambient state (ADR-0247): whether a promotion comes from the connection's own callback, which would wait for
    // itself.
    private static readonly AsyncLocal<NotificationScope?> CurrentNotification = new();
}
"""
# Prose and generated text that name ambient state, which is not ambient state.
PROSE = """namespace Elarion.MultiTenancy;

/// <summary>State lives on the scoped instance rather than in an <c>AsyncLocal</c>.</summary>
internal sealed class TenantContext {
    // Not a ThreadLocal<T> and not a [ThreadStatic] field: a scoped service.
    /* An AsyncLocal<string> was tried. */
    private const string Emitted = "private static readonly AsyncLocal<int> Depth = new();";
    private const string Verbatim = @"[ThreadStatic] ""static"" ThreadLocal<int> x;";
    private const string Raw = \"\"\"
        private static readonly global::System.Threading.AsyncLocal<int> Depth = new();
        \"\"\";
    private const char Quote = '"';
    private readonly string _name = "AsyncLocal<";
}
"""
GRANT = """<Project Sdk="Microsoft.NET.Sdk">
  <ItemGroup>
    <!-- <InternalsVisibleTo Include="Elarion.Old"/> -->
    <InternalsVisibleTo Include="{friends}"/>
  </ItemGroup>
</Project>
"""
PACKAGES = """---
title: Packages
description: Every package.
---

| Package | Add it when |
| --- | --- |
| `Elarion` | Always. |
| `Elarion.Connections` | A client stays connected. |
| `lib` | A frontend needs it. |
""" + "".join(f"| `{name}` | An application has a DbContext. |\n" for name in EF_CORE)
PROJECT = "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <ItemGroup>\n    {reference}\n  </ItemGroup>\n</Project>\n"
FIXTURE = {
    "AGENTS.md": "# Example\n",
    "CLAUDE.md": "@AGENTS.md\n",
    "GLOSSARY.md": PAGE.format(type="Glossary", title="Glossary"),
    ".agents/skills/verify/SKILL.md": "---\nname: verify\ndescription: Run the checks.\n---\n# Verify\n",
    ".github/instructions/tests.instructions.md": "---\napplyTo: \"**/tests/**\"\n---\n# Tests\n",
    ".claude/rules/tests.md": "---\npaths:\n  - \"**/tests/**\"\n---\nThe rules are in `.github/instructions/tests.instructions.md`.\n",
    ".mcp.json": '{"mcpServers": {"github": {"type": "http", "url": "https://example.com/mcp/"}}}\n',
    "docs/index.md": "---\nokf_version: \"0.2\"\n---\n# Knowledge\n\n* [Guide](guide.md) - how it is kept.\n* [Decisions](decisions/index.md) - the ADRs.\n* [Log](log.md) - changes.\n",
    "docs/guide.md": PAGE.format(type="Guide", title="Guide"),
    "docs/log.md": "# Log\n\n## 2026-02-01\n\n* **Update**: [guide](guide.md)\n\n## 2026-01-01\n\n* **Creation**: [index](index.md)\n",
    "docs/decisions/index.md": "# Decisions\n\n* [ADR-0001](0001-one.md) - One\n",
    "docs/decisions/0001-one.md": ADR.format(number="0001", status="stable", word="Accepted"),
    "docs/meta.json": '{"title": "Docs", "root": true, "pages": ["index", "concepts", "reference"]}\n',
    "docs/index.mdx": MDX.format(title="Introduction"),
    "docs/concepts/meta.json": '{"title": "Concepts", "pages": ["handlers"]}\n',
    "docs/concepts/index.mdx": MDX.format(title="Concepts"),
    "docs/concepts/handlers.mdx": MDX.format(title="Handlers"),
    "docs/reference/meta.json": '{"title": "Reference", "pages": ["packages"]}\n',
    "docs/reference/packages.mdx": PACKAGES,
    "specs/0001-example.md": SPEC.format(status="stable"),
    "package.json": '{"private": true, "workspaces": ["src/lib", "samples/app"]}\n',
    "package-lock.json": '{"packages": {"": {}, "node_modules/lib": {"link": true}, "node_modules/react": {"version": "19.3.1"}, '
                         '"node_modules/vite": {"version": "8.4.2"}, "node_modules/tslib": {"version": "2.9.1"}, '
                         '"node_modules/vite/node_modules/tslib": {"version": "2.8.1"}}}\n',
    "src/lib/package.json": '{"name": "lib", "peerDependencies": {"react": ">=19"}, "devDependencies": {"react": "^19.3.1"}}\n',
    "samples/app/package.json": '{"name": "app", "dependencies": {"lib": "file:../../src/lib", "react": "^19.3.1", "vite": "^8.3.1"}}\n',
    "src/Elarion.Messaging.InMemory/EventDispatchPump.cs": PUMP,
    "src/Elarion.Connections/ClientConnectionRegistry.cs": REGISTRY,
    "src/Elarion/MultiTenancy/TenantContext.cs": PROSE,
    "src/Elarion/Elarion.csproj": GRANT.format(friends="Elarion.Tests;Elarion.Benchmarks"),
    "src/Elarion.Connections/Elarion.Connections.csproj": GRANT.format(friends="Elarion.Tests"),
    # The projects that may reference EF Core: the list has to match what is there.
    **{f"src/{name}/{name}.csproj": PROJECT.format(reference='<PackageReference Include="Microsoft.EntityFrameworkCore"/>') for name in EF_CORE},
}


class RepositoryCheck(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = Path(self.tmp.name)
        for rel, text in FIXTURE.items():
            self.write(rel, text)
        os.symlink("../.agents/skills", self.root / ".claude" / "skills")
        (self.root / ".cursor").mkdir()
        os.symlink("../.mcp.json", self.root / ".cursor" / "mcp.json")

    def tearDown(self):
        self.tmp.cleanup()

    def write(self, rel, text):
        path = self.root / rel
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(text, encoding="utf-8")

    def edit(self, rel, old, new):
        path = self.root / rel
        text = path.read_text(encoding="utf-8")
        self.assertIn(old, text)
        path.write_text(text.replace(old, new, 1), encoding="utf-8")

    def assertFinding(self, path, *words):
        findings = check(self.root)
        hits = [f for f in findings if f.startswith(path) and all(w in f for w in words)]
        self.assertTrue(hits, f"no finding for {path} with {words}; got {findings}")

    def test_a_consistent_repository_passes(self):
        self.assertEqual(check(self.root), [])

    def test_a_router_with_content_is_reported(self):
        self.write("CLAUDE.md", "@AGENTS.md\n\nAlways use tabs.\n")
        self.assertFinding("CLAUDE.md", "only `@AGENTS.md`")

    def test_an_agents_md_without_router_is_reported(self):
        self.write("app/AGENTS.md", "# app\n")
        self.assertFinding("app/AGENTS.md", "no CLAUDE.md router")

    def test_a_mirror_with_different_globs_is_reported(self):
        self.edit(".claude/rules/tests.md", "**/tests/**", "**/test/**")
        self.assertFinding(".claude/rules/tests.md", "differ from applyTo")

    def test_a_mirror_that_repeats_the_rule_is_reported(self):
        self.edit(".claude/rules/tests.md", "The rules are", "word " * 70 + "The rules are")
        self.assertFinding(".claude/rules/tests.md", "a mirror is a pointer")

    def test_a_mirror_without_source_is_reported(self):
        self.write(".claude/rules/api.md", "---\npaths:\n  - \"api/**\"\n---\nSee `.github/instructions/api.instructions.md`.\n")
        self.assertFinding(".claude/rules/api.md", "no source")

    def test_a_skill_whose_name_differs_from_its_folder_is_reported(self):
        self.edit(".agents/skills/verify/SKILL.md", "name: verify", "name: check")
        self.assertFinding(".agents/skills/verify/SKILL.md", "must equal the folder name")

    def test_a_broken_link_for_a_harness_is_reported(self):
        (self.root / ".cursor" / "mcp.json").unlink()
        self.assertFinding(".cursor/mcp.json", "missing")

    def test_an_mcp_server_without_a_target_is_reported(self):
        self.write(".mcp.json", '{"mcpServers": {"github": {"type": "http"}}}\n')
        self.assertFinding(".mcp.json", "needs a url")

    def test_a_published_page_without_title_or_description_is_reported(self):
        self.edit("docs/concepts/handlers.mdx", "description: What Handlers is.\n", "")
        self.assertFinding("docs/concepts/handlers.mdx", "`description`")

    def test_a_published_page_missing_from_the_navigation_is_reported(self):
        self.write("docs/concepts/modules.mdx", MDX.format(title="Modules"))
        self.assertFinding("docs/concepts/modules.mdx", "not listed in docs/concepts/meta.json")

    def test_a_published_page_kept_out_of_the_navigation_on_purpose_passes(self):
        self.write("docs/concepts/moved.mdx", MDX.format(title="Moved"))
        self.edit("docs/concepts/meta.json", '"handlers"', '"handlers", "!moved"')
        self.assertEqual(check(self.root), [])

    def test_a_folder_of_published_pages_missing_from_the_navigation_is_reported(self):
        self.write("docs/capabilities/meta.json", '{"title": "Reference", "pages": ["attributes"]}\n')
        self.write("docs/capabilities/attributes.mdx", MDX.format(title="Attributes"))
        self.assertFinding("docs/capabilities", "folder not listed in docs/meta.json")

    def test_a_navigation_entry_without_a_page_is_reported(self):
        self.edit("docs/concepts/meta.json", '"handlers"', '"handlers", "modules"')
        self.assertFinding("docs/concepts/meta.json", "'modules'")

    def test_a_published_page_needs_no_bundle_frontmatter_or_index_entry(self):
        self.write("docs/concepts/modules.mdx", MDX.format(title="Modules"))
        self.edit("docs/concepts/meta.json", '"handlers"', '"handlers", "modules", "---Advanced---", "..."')
        self.assertEqual(check(self.root), [])

    def test_an_adr_outside_docs_decisions_is_reported(self):
        self.write("docs/adr/0002-two.md", ADR.format(number="0002", status="draft", word="Proposed"))
        self.assertFinding("docs/adr", "docs/decisions")

    def test_an_adr_whose_status_disagrees_with_its_frontmatter_is_reported(self):
        self.edit("docs/decisions/0001-one.md", "- Status: Accepted", "- Status: Proposed")
        self.assertFinding("docs/decisions/0001-one.md", "status: draft")

    def test_a_superseded_adr_without_its_successor_is_reported(self):
        self.write("docs/decisions/0001-one.md", ADR.format(number="0001", status="deprecated", word="Superseded by ADR-0002"))
        self.assertFinding("docs/decisions/0001-one.md", "superseded_by")

    def test_an_adr_whose_heading_number_differs_from_its_file_is_reported(self):
        self.edit("docs/decisions/0001-one.md", "# ADR-0001: One", "# ADR-0002: One")
        self.assertFinding("docs/decisions/0001-one.md", "ADR-0001")

    def test_a_reused_adr_number_is_reported(self):
        self.write("docs/decisions/0001-other.md", ADR.format(number="0001", status="stable", word="Accepted"))
        self.edit("docs/decisions/index.md", "- One\n", "- One\n* [ADR-0001](0001-other.md) - Other\n")
        self.assertFinding("docs/decisions/0001-other.md", "already used by 0001-one.md")

    def test_a_file_in_a_build_output_or_worktree_folder_is_not_reported(self):
        self.write("src/App/bin/Release/AGENTS.md", "# copied by a build\n")
        self.write("website/node_modules/pkg/AGENTS.md", "# a dependency's\n")
        self.write(".claude/worktrees/other/AGENTS.md", "# another checkout\n")
        self.assertEqual(check(self.root), [])

    def test_an_unlisted_page_is_reported(self):
        self.write("docs/runbook.md", PAGE.format(type="Runbook", title="Runbook"))
        self.assertFinding("docs/runbook.md", "not listed in docs/index.md")

    def test_a_page_without_type_is_reported(self):
        self.edit("docs/guide.md", "type: Guide\n", "")
        self.assertFinding("docs/guide.md", "`type`")

    def test_a_page_with_an_unknown_status_is_reported(self):
        self.edit("docs/guide.md", "status: stable", "status: accepted")
        self.assertFinding("docs/guide.md", "'accepted'")

    def test_an_index_with_prose_is_reported(self):
        self.edit("docs/index.md", "# Knowledge\n", "# Knowledge\n\nThis folder holds everything.\n")
        self.assertFinding("docs/index.md", "only headings")

    def test_a_log_not_newest_first_is_reported(self):
        self.write("docs/log.md", "# Log\n\n## 2026-01-01\n\n* **Update**: [a](index.md)\n\n## 2026-02-01\n\n* **Update**: [b](index.md)\n")
        self.assertFinding("docs/log.md", "newest first")

    def test_a_spec_without_status_is_reported(self):
        self.edit("specs/0001-example.md", "status: stable\n", "")
        self.assertFinding("specs/0001-example.md", "no status")

    def test_an_approved_spec_without_a_required_section_is_reported(self):
        self.edit("specs/0001-example.md", "## Out of scope\n", "## Not covered\n")
        self.assertFinding("specs/0001-example.md", "`## Out of scope`")

    def test_an_approved_spec_with_a_duplicated_requirement_number_is_reported(self):
        self.edit("specs/0001-example.md", "- FR-002:", "- FR-001:")
        self.assertFinding("specs/0001-example.md", "FR-001")

    def test_a_draft_spec_with_an_open_clarification_passes(self):
        self.write("specs/0001-example.md", SPEC.format(status="draft").replace("Something useful.", "[NEEDS CLARIFICATION: who uses this?]"))
        self.assertEqual(check(self.root), [])

    def test_a_file_in_a_raw_or_scratch_folder_is_not_reported(self):
        self.write("raw/web/page.md", "# Stored as received\n")
        self.write(".scratch/notes.md", "# Notes\n")
        self.assertEqual(check(self.root), [])

    def test_a_package_that_the_lockfile_resolves_to_two_copies_is_reported(self):
        self.edit("package-lock.json", '"node_modules/vite": {', '"samples/app/node_modules/react": {"version": "19.3.0"}, "node_modules/vite": {')
        self.assertFinding("package-lock.json", "react", "2 copies", "samples/app/node_modules/react")

    def test_a_package_that_only_a_dependency_duplicates_passes(self):
        self.assertEqual(check(self.root), [])
        self.assertIn("node_modules/vite/node_modules/tslib", (self.root / "package-lock.json").read_text(encoding="utf-8"))

    def test_a_workspace_member_with_its_own_lockfile_is_reported(self):
        self.write("samples/app/package-lock.json", '{"packages": {}}\n')
        self.assertFinding("samples/app/package-lock.json", "workspace member")

    def test_a_package_that_links_a_repository_package_outside_the_workspace_is_reported(self):
        self.write("samples/other/package.json", '{"name": "other", "dependencies": {"lib": "file:../../src/lib"}}\n')
        self.assertFinding("samples/other/package.json", "lib", "workspaces")

    def test_a_package_outside_the_workspace_that_links_a_file_outside_the_repository_passes(self):
        self.write("samples/other/package.json", '{"name": "other", "dependencies": {"vendor": "file:../../../vendor"}}\n')
        self.assertEqual(check(self.root), [])

    def test_a_workspace_without_a_root_lockfile_is_reported(self):
        (self.root / "package-lock.json").unlink()
        self.assertFinding("package-lock.json", "missing")

    def test_an_async_local_under_src_that_adr_0247_does_not_keep_is_reported(self):
        self.write("src/Elarion/Messaging/Bus.cs",
                   "internal sealed class Bus {\n    private static readonly AsyncLocal<int> Depth = new();\n}\n")
        self.assertFinding("src/Elarion/Messaging/Bus.cs", "line 2", "ambient state", "ADR-0247")

    def test_a_thread_local_under_src_that_adr_0247_does_not_keep_is_reported(self):
        self.write("src/Elarion/Cache.cs", "class Cache {\n    readonly System.Threading.ThreadLocal<int> _slot = new();\n}\n")
        self.assertFinding("src/Elarion/Cache.cs", "line 2", "ADR-0247")

    def test_a_thread_static_field_under_src_that_adr_0247_does_not_keep_is_reported(self):
        self.write("src/Elarion/Pool.cs", "class Pool {\n    [ThreadStatic]\n    private static int _count;\n}\n")
        self.assertFinding("src/Elarion/Pool.cs", "line 2", "ADR-0247")
        self.write("src/Elarion/Pool.cs", "class Pool {\n    [System.ThreadStaticAttribute] private static int _count;\n}\n")
        self.assertFinding("src/Elarion/Pool.cs", "line 2", "ADR-0247")

    def test_a_second_value_in_a_file_adr_0247_keeps_is_reported(self):
        self.edit("src/Elarion.Connections/ClientConnectionRegistry.cs", "}\n",
                  "    // Ambient state (ADR-0247): another reason.\n    private static readonly AsyncLocal<int> Other = new();\n}\n")
        self.assertFinding("src/Elarion.Connections/ClientConnectionRegistry.cs", "line 8", "ADR-0247 does not keep")

    def test_a_kept_value_without_its_comment_is_reported(self):
        self.edit("src/Elarion.Messaging.InMemory/EventDispatchPump.cs",
                  "    // Ambient state (ADR-0247): whether a publish comes from the flow that reads the channel, which must not wait for\n"
                  "    // room in it.\n", "")
        self.assertFinding("src/Elarion.Messaging.InMemory/EventDispatchPump.cs", "DeliveryFlow",
                           "// Ambient state (ADR-0247):")

    def test_a_kept_value_whose_comment_starts_otherwise_is_reported(self):
        self.edit("src/Elarion.Connections/ClientConnectionRegistry.cs", "// Ambient state (ADR-0247): whether",
                  "// Whether, ambient state (ADR-0247):")
        self.assertFinding("src/Elarion.Connections/ClientConnectionRegistry.cs", "CurrentNotification",
                           "// Ambient state (ADR-0247):")

    def test_a_kept_value_whose_comment_names_no_reason_is_reported(self):
        self.write("src/Elarion.Messaging.InMemory/EventDispatchPump.cs",
                   "class EventDispatchPump {\n    // Ambient state (ADR-0247):\n"
                   "    private static readonly AsyncLocal<EventDispatchPump?> DeliveryFlow = new();\n}\n")
        self.assertFinding("src/Elarion.Messaging.InMemory/EventDispatchPump.cs", "line 3", "names its reason")

    def test_a_kept_value_with_a_blank_line_between_it_and_its_comment_is_reported(self):
        self.edit("src/Elarion.Connections/ClientConnectionRegistry.cs", "    // itself.\n", "    // itself.\n\n")
        self.assertFinding("src/Elarion.Connections/ClientConnectionRegistry.cs", "CurrentNotification", "directly preceded")

    def test_ambient_state_named_in_a_comment_or_a_string_passes(self):
        self.assertIn("AsyncLocal", (self.root / "src/Elarion/MultiTenancy/TenantContext.cs").read_text(encoding="utf-8"))
        self.assertEqual(check(self.root), [])

    def test_ambient_state_outside_src_or_in_build_output_is_not_reported(self):
        self.write("tests/Elarion.Tests/FlowTests.cs", "class FlowTests {\n    static AsyncLocal<int> Value = new();\n}\n")
        self.write("src/Elarion/obj/Release/Generated.cs", "class G {\n    static AsyncLocal<int> Value = new();\n}\n")
        self.assertEqual(check(self.root), [])

    def test_a_project_that_opens_its_internals_to_another_package_is_reported(self):
        self.write("src/Elarion/Elarion.csproj", GRANT.format(friends="Elarion.Tests;Elarion.Jobs"))
        self.assertFinding("src/Elarion/Elarion.csproj", "Elarion to Elarion.Jobs", "ADR-0305")

    def test_a_source_file_that_opens_internals_to_another_package_is_reported(self):
        self.write("src/Elarion/Friends.cs", '[assembly: InternalsVisibleTo("Elarion.Jobs, PublicKey=0024")]\n')
        self.assertFinding("src/Elarion/Friends.cs", "Elarion to Elarion.Jobs", "ADR-0305")
        self.write("src/Elarion/Friends.cs", "[assembly: InternalsVisibleToAttribute(Friends.Jobs)]\n")
        self.assertFinding("src/Elarion/Friends.cs", "not written out")

    def test_generated_text_that_opens_internals_passes(self):
        self.write("src/Elarion/Emitter.cs", 'class E {\n    const string Text = "[assembly: InternalsVisibleTo(\\"Elarion.Jobs\\")]";\n}\n')
        self.assertEqual(check(self.root), [])

    def test_a_package_without_a_row_on_the_package_page_is_reported(self):
        self.write("src/Elarion.Jobs/Elarion.Jobs.csproj", GRANT.format(friends="Elarion.Tests"))
        self.assertFinding("src/Elarion.Jobs/Elarion.Jobs.csproj", "Elarion.Jobs has no row")
        self.write("src/pwa/package.json", '{"name": "@example/pwa"}\n')
        self.assertFinding("src/pwa/package.json", "@example/pwa has no row")

    def test_a_project_or_a_member_that_is_no_package_needs_no_row(self):
        self.write("src/Elarion.Generators/Elarion.Generators.csproj", "<Project><PropertyGroup><IsPackable>false</IsPackable></PropertyGroup></Project>\n")
        self.write("src/tool/package.json", '{"name": "tool", "private": true}\n')
        self.assertEqual(check(self.root), [])

    def test_spec_0152_fr_014_a_project_that_is_not_listed_and_references_ef_core_is_reported(self):
        for reference in ('<PackageReference Include="Microsoft.EntityFrameworkCore.Relational"/>',
                          '<PackageReference PrivateAssets="all" Include="Npgsql.EntityFrameworkCore.PostgreSQL"/>',
                          '<ProjectReference\n        Include="..\\Elarion.EntityFrameworkCore\\Elarion.EntityFrameworkCore.csproj"/>'):
            with self.subTest(reference):
                self.write("src/Elarion.Queues/Elarion.Queues.csproj", PROJECT.format(reference=reference))
                self.assertFinding("src/Elarion.Queues/Elarion.Queues.csproj", "ADR-0303", "an extension needs a decision record")

    def test_spec_0152_fr_014_a_sample_that_references_the_adapter_is_reported(self):
        self.write("samples/Shop/Shop.csproj",
                   PROJECT.format(reference='<ProjectReference Include="../../src/Elarion.EntityFrameworkCore/Elarion.EntityFrameworkCore.csproj"/>'))
        self.assertFinding("samples/Shop/Shop.csproj", "Elarion.EntityFrameworkCore", "ADR-0303")

    def test_spec_0152_fr_014_a_listed_project_that_is_gone_or_has_no_such_reference_is_reported(self):
        name = "Elarion.EntityFrameworkCore.BulkOperations"
        self.write(f"src/{name}/{name}.csproj", PROJECT.format(reference='<PackageReference Include="Npgsql"/>'))
        self.assertFinding("tools/check_repo.py", name, "delete the entry", "ADR-0303")
        (self.root / f"src/{name}/{name}.csproj").unlink()
        self.assertFinding("tools/check_repo.py", name, "delete the entry", "ADR-0303")

    def test_spec_0152_fr_014_a_comment_and_the_tests_pass(self):
        self.write("src/Elarion/Elarion.csproj",
                   PROJECT.format(reference='<!-- <PackageReference Include="Microsoft.EntityFrameworkCore"/> -->'))
        self.write("tests/Elarion.Tests/Elarion.Tests.csproj",
                   PROJECT.format(reference='<PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite"/>'))
        self.assertEqual(check(self.root), [])

    def test_spec_0152_fr_015_linq_outside_the_adapter_is_reported(self):
        for line in ("using System.Linq.Expressions;", "public interface IRows<T> { IQueryable<T> Rows { get; } }",
                     "public delegate void Filter<T>(Expression<Func<T, bool>> rule);",
                     "sealed class V : System.Linq.Expressions.ExpressionVisitor { }"):
            with self.subTest(line):
                self.write("src/Elarion/Rows.cs", f"namespace Elarion;\n\n{line}\n")
                self.assertFinding("src/Elarion/Rows.cs", "line 3", "ADR-0303", "an extension needs a decision record")

    def test_spec_0152_fr_015_linq_in_the_adapter_a_generator_a_comment_or_the_tests_passes(self):
        code = "public interface IRows<T> { IQueryable<T> Rows { get; } }\n"
        self.write("src/Elarion.EntityFrameworkCore/Rows.cs", code)
        self.write("src/Elarion.Sql.Generators/Rows.cs", code)
        self.write("tests/Elarion.Tests/Rows.cs", code)
        self.write("src/Elarion/Rows.cs", "/// <summary>Not an IQueryable.</summary>\n"
                                          "class Rows { const string Name = \"System.Linq.Expressions\"; Regex Expression; }\n")
        self.assertEqual(check(self.root), [])

    def test_spec_0152_fr_016_a_context_in_the_code_of_a_page_is_reported(self):
        for fence in ("```csharp", "```csharp title=\"Program.cs\"", "  ```cs"):
            with self.subTest(fence):
                self.write("docs/concepts/handlers.mdx", MDX.format(title="Handlers")
                           + f"\n{fence}\npublic sealed class Get(AppDbContext db);\n```\n")
                self.assertFinding("docs/concepts/handlers.mdx", "line", "DbContext", "EF_PAGES", "ADR-0303")

    def test_spec_0152_fr_016_prose_other_code_and_the_listed_pages_pass(self):
        block = "\n```csharp\npublic sealed class Get(AppDbContext db);\n```\n"
        self.write("docs/concepts/handlers.mdx", MDX.format(title="Handlers")
                   + "\nAn `AppDbContext` joins the session.\n\n```bash\ndb status AppDbContext\n```\n\n```csharp\nGet(ISqlSession db);\n```\n")
        names = sorted(Path(page).stem for page in EF_PAGES if page.startswith("capabilities/"))
        self.write("docs/meta.json", '{"title": "Docs", "root": true, "pages": ["index", "concepts", "capabilities", "reference"]}\n')
        self.write("docs/capabilities/meta.json", json.dumps({"title": "Capabilities", "pages": names}) + "\n")
        for page, (blocks, _) in EF_PAGES.items():
            if page.startswith("capabilities/"):
                self.write(f"docs/{page}", MDX.format(title="Page") + block * (blocks or 3))
        self.assertEqual(check(self.root), [])
        self.write("docs/capabilities/protected-columns.mdx", MDX.format(title="Page") + block * 2)
        self.assertFinding("docs/capabilities/protected-columns.mdx", "DbContext", "ADR-0303")

    def test_the_check_reports_every_finding_of_a_run(self):
        self.write("CLAUDE.md", "content\n")
        self.edit("docs/guide.md", "type: Guide\n", "")
        self.assertGreaterEqual(len(check(self.root)), 2)


if __name__ == "__main__":
    unittest.main()
