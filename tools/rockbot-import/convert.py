#!/usr/bin/env python3
"""One-time import of RockBot's long-term knowledge into a mini-RockBot workspace.

Reads a copy of RockBot's agent data directory (/data/agent in its pod) and writes a tree shaped
like mini's workspace:

  memory/rockbot/<category>.md   live memory entries, one bullet per fact, one file per category
  rockbot-import/README.md       what this is, for the model doing the curation
  rockbot-import/skills/...      RockBot's skills as SKILL.md folders (staged, not live)
  rockbot-import/profile/*.md    soul, directives, style and the other profile documents
  rockbot-import/knowledge-graph.md   entities and triples, if any

Archived and superseded memories are skipped, and so are claim/capability entries, which describe
RockBot's own tools. Nothing in memory/rockbot is indexed in MEMORY.md: a curation run in mini
decides what to keep and indexes it.

Reads RockBot's on-disk formats (MemoryEntry, Skill, KnowledgeEntity, KnowledgeTriple) as of
MarimerLLC/rockbot dee954a. Standard library only, so it runs in mini's sandbox.

Usage: python3 -I convert.py <rockbot-agent-dir> <output-dir>
"""
import json
import re
import shutil
import sys
from collections import defaultdict
from pathlib import Path

SKIP_CATEGORY_PREFIXES = ("claim/",)


def load_json(path: Path):
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as ex:
        print(f"  skipped {path}: {ex}", file=sys.stderr)
        return None


def get(d: dict, key: str, default=None):
    """RockBot writes camelCase but reads case-insensitively; accept either."""
    if key in d:
        return d[key]
    return d.get(key[0].upper() + key[1:], default)


def slug(text: str) -> str:
    return re.sub(r"[^a-z0-9]+", "-", text.lower()).strip("-") or "general"


def one_line(text: str) -> str:
    return " ".join(str(text).split())


def convert_memory(src: Path, out: Path) -> dict:
    stats = defaultdict(int)
    by_category = defaultdict(list)
    for file in sorted(src.rglob("*.json")):
        if any(part.startswith(".") for part in file.relative_to(src).parts):
            continue  # .embeddings and other caches
        entry = load_json(file)
        if not isinstance(entry, dict) or get(entry, "content") is None:
            stats["unreadable"] += 1
            continue
        if get(entry, "archivedAt") or get(entry, "supersededBy"):
            stats["archived or superseded"] += 1
            continue
        category = get(entry, "category") or "uncategorized"
        if category.startswith(SKIP_CATEGORY_PREFIXES):
            stats["claims about RockBot's tools"] += 1
            continue
        by_category[category].append(entry)
        stats["kept"] += 1

    target = out / "memory" / "rockbot"
    target.mkdir(parents=True, exist_ok=True)
    for category, entries in sorted(by_category.items()):
        entries.sort(key=lambda e: (-(get(e, "importanceScore") or 0.5),
                                    str(get(e, "lastSeenAt") or get(e, "createdAt") or "")),)
        lines = ["---",
                 f"name: rockbot-{slug(category)}",
                 f"description: Facts RockBot kept under {category}, imported for curation",
                 "---",
                 f"# {category} (from RockBot)",
                 ""]
        for e in entries:
            content = str(get(e, "content")).strip().replace("\r\n", "\n")
            first, *rest = content.split("\n")
            meta = []
            tags = get(e, "tags") or []
            if tags:
                meta.append("tags: " + ", ".join(tags))
            seen = str(get(e, "lastSeenAt") or get(e, "createdAt") or "")[:10]
            if seen:
                meta.append(seen)
            reinforced = get(e, "reinforcementCount") or 1
            if reinforced > 1:
                meta.append(f"seen {reinforced}x")
            lines.append(f"- {first}" + (f" _({'; '.join(meta)})_" if meta and not rest else ""))
            lines.extend(f"  {line}" for line in rest)
            if rest and meta:
                lines.append(f"  _({'; '.join(meta)})_")
        (target / f"{slug(category)}.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    stats["category files"] = len(by_category)
    return stats


def convert_skills(src: Path, out: Path) -> dict:
    stats = defaultdict(int)
    target = out / "rockbot-import" / "skills"
    for file in sorted(src.rglob("*.json")):
        rel = file.relative_to(src)
        if any(part.endswith(".resources") or part.startswith(".") for part in rel.parts[:-1]):
            continue
        skill = load_json(file)
        if not isinstance(skill, dict) or not get(skill, "content"):
            stats["unreadable"] += 1
            continue
        name = get(skill, "name") or rel.with_suffix("").as_posix()
        folder = target / slug(name.replace("/", "-"))
        folder.mkdir(parents=True, exist_ok=True)
        summary = one_line(get(skill, "summary") or "")
        header = ["---", f"name: {slug(name.replace('/', '-'))}",
                  f"description: {json.dumps(summary or 'Imported from RockBot')}", "---", "",
                  f"_RockBot skill `{name}`"
                  + (" (a tool guide maintained in RockBot's code)" if get(skill, "codeOwned") else "")
                  + f", last used {str(get(skill, 'lastUsedAt') or 'never')[:10]}._"]
        related = (get(skill, "requires") or []) + (get(skill, "seeAlso") or [])
        if related:
            header.append(f"_Related RockBot skills: {', '.join(related)}._")
        (folder / "SKILL.md").write_text("\n".join(header) + "\n\n" + get(skill, "content").strip() + "\n",
                                          encoding="utf-8")
        resources = file.with_name(file.stem + ".resources")
        if resources.is_dir():
            shutil.copytree(resources, folder / "resources", dirs_exist_ok=True)
        stats["code-owned tool guides" if get(skill, "codeOwned") else "learned"] += 1
    return stats


def convert_profile(src: Path, out: Path) -> int:
    target = out / "rockbot-import" / "profile"
    copied = 0
    for file in sorted(src.glob("*.md")):
        target.mkdir(parents=True, exist_ok=True)
        shutil.copy2(file, target / file.name)
        copied += 1
    return copied


def convert_graph(src: Path, out: Path) -> int:
    entities = {}
    for file in sorted((src / "entities").glob("*.json")):
        e = load_json(file)
        if isinstance(e, dict):
            entities[get(e, "id")] = e
    triples = [t for t in (load_json(f) for f in sorted((src / "triples").glob("*.json"))) if isinstance(t, dict)]
    if not entities and not triples:
        return 0

    def label(ref):
        e = entities.get(ref)
        return get(e, "name") if e else ref

    lines = ["# RockBot's knowledge graph", "", "## Entities", ""]
    for e in sorted(entities.values(), key=lambda e: str(get(e, "name"))):
        aliases = get(e, "aliases") or []
        lines.append(f"- {get(e, 'name')} ({get(e, 'entityType')})"
                     + (f", also {', '.join(aliases)}" if aliases else ""))
    lines += ["", "## Facts (subject | predicate | object | confidence)", ""]
    for t in sorted(triples, key=lambda t: (str(label(get(t, "subject"))), str(get(t, "predicate")))):
        lines.append(f"- {label(get(t, 'subject'))} | {get(t, 'predicate')} | {label(get(t, 'object'))}"
                     f" | {get(t, 'confidence')}")
    path = out / "rockbot-import" / "knowledge-graph.md"
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")
    return len(entities) + len(triples)


README = """# Imported from RockBot

RockBot's long-term knowledge, converted once into files. Nothing here is in your prompt yet.

- `memory/rockbot/<category>.md`: RockBot's live memories (archived and superseded ones left out),
  one file per category, highest-importance facts first. Dates are when RockBot last saw each fact.
- `rockbot-import/skills/`: RockBot's skills as SKILL.md folders. They name RockBot's tools
  (`get_skill`, `save_memory`, `mcp_call_tool` and so on), not yours, so adapt one before you move it
  into `skills/`. "Tool guides maintained in RockBot's code" describe MCP servers; the server details
  may still help.
- `rockbot-import/profile/`: RockBot's soul, directives and style. Its directives describe RockBot's
  harness; keep what describes the user and how they want things done.
- `rockbot-import/knowledge-graph.md`: entities and relations, if RockBot had any.

Some of this is stale or wrong: RockBot's memories were written by a model and consolidated by one.
"""


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    src, out = Path(sys.argv[1]), Path(sys.argv[2])
    if not src.is_dir():
        print(f"{src} is not a directory", file=sys.stderr)
        return 2
    out.mkdir(parents=True, exist_ok=True)
    print("memory:", dict(convert_memory(src / "memory", out)) if (src / "memory").is_dir() else "none")
    print("skills:", dict(convert_skills(src / "skills", out)) if (src / "skills").is_dir() else "none")
    print("profile files:", convert_profile(src, out))
    print("knowledge graph items:", convert_graph(src / "knowledge-graph", out))
    (out / "rockbot-import").mkdir(parents=True, exist_ok=True)
    (out / "rockbot-import" / "README.md").write_text(README, encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
