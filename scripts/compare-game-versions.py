"""Compares game methods between two decompilations (docs/PLAN.md, section 6, step 4).

    python scripts/compare-game-versions.py .decompiled-1.4.8 .decompiled Type.Method [Type.Method ...]
    powershell -File scripts/check-targets.ps1 -List | python scripts/compare-game-versions.py OLD NEW -
    python scripts/compare-game-versions.py OLD NEW --saveable     saved members added, removed, retyped

Prints a diff per changed method. "Type.*" compares the whole type.
"""
import difflib
import os
import re
import sys


def index(root):
    files = {}
    for folder, _, names in os.walk(root):
        for name in names:
            if name.endswith(".cs"):
                files.setdefault(name[:-3], []).append(os.path.join(folder, name))
    return files


def read(path):
    with open(path, encoding="utf-8-sig") as f:
        return f.read().splitlines()


def member(lines, name):
    """All members called name (overloads, properties): from the declaration to its closing brace."""
    out = []
    declaration = re.compile(r"^\t+(?:public|private|protected|internal|static|override|virtual|abstract|sealed|readonly|\s)+[^=;(]*\b%s\b\s*(\(|$|=>|\{|<|=|;)" % re.escape(name))
    i = 0
    while i < len(lines):
        if declaration.match(lines[i]):
            indent = len(lines[i]) - len(lines[i].lstrip("\t"))
            j = i
            if not lines[i].rstrip().endswith(";"):
                while j + 1 < len(lines) and not re.match(r"^\t{%d}\}[;]?$" % indent, lines[j]):
                    j += 1
            out += lines[i:j + 1] + [""]
            i = j
        i += 1
    return out


def saveable(files):
    """(type, member) -> declared type, for [SaveableField]/[SaveableProperty] members."""
    out = {}
    for name, paths in files.items():
        for path in paths:
            lines = read(path)
            for i, line in enumerate(lines):
                if re.match(r"^\s*\[Saveable(Field|Property)\(", line):
                    j = i + 1
                    while lines[j].strip().startswith("["):
                        j += 1
                    m = re.match(r"\s*(?:(?:public|private|protected|internal|readonly|static|virtual|override|new|volatile)\s+)*(.+?)\s+(\w+)\s*(?:;|=|\{|$)", lines[j])
                    if m:
                        out[(name, m.group(2))] = m.group(1)
    return out


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    old, new = index(sys.argv[1]), index(sys.argv[2])
    names = sys.argv[3:]
    if names == ["--saveable"]:
        a, b = saveable(old), saveable(new)
        for key in sorted(set(a) | set(b)):
            if a.get(key) != b.get(key):
                kind = "added" if key not in a else "removed" if key not in b else "retyped"
                print(f"{kind:8} {'.'.join(key)}: {a.get(key, '')} -> {b.get(key, '')}")
        return
    if names == ["-"]:
        names = [m.group(1) for m in (re.search(r"^(?:patch|method|setter) ([\w`]+\.\w+)", line) for line in sys.stdin) if m]
    same = []
    for full in dict.fromkeys(names):
        type_name, method = full.rsplit(".", 1)
        texts = []
        for files in (old, new):
            lines = [line for path in sorted(files.get(type_name, [])) for line in read(path)]
            texts.append(lines if method == "*" else member(lines, method))
        if not texts[0] and not texts[1]:
            print(f"##### {full}: not found in either")
        elif texts[0] == texts[1]:
            same.append(full)
        else:
            print(f"##### {full}")
            print("\n".join(list(difflib.unified_diff(texts[0], texts[1], lineterm="", n=2))[2:]))
    print(f"unchanged ({len(same)}): {', '.join(same)}")


main()
