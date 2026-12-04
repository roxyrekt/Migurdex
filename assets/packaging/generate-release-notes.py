#!/usr/bin/env python3
import argparse
import pathlib
import re
import subprocess
import sys

DEFAULT_REPO = "roxyrekt/Migurdex"

MERGE_PR_RE = re.compile(r"^Merge pull request #(\d+)\b", re.IGNORECASE)
MERGE_BRANCH_RE = re.compile(r"^Merge branch\b", re.IGNORECASE)
TRAILING_PR_RE = re.compile(r"\s*\(#(\d+)\)\s*$")
CONVENTIONAL_RE = re.compile(
    r"^(?P<type>[a-zA-Z]+)(?:\((?P<scope>[^)]+)\))?(?P<breaking>!)?:\s*(?P<desc>.+)$"
)
BREAKING_BODY_RE = re.compile(r"^BREAKING[ -]CHANGE:\s*", re.IGNORECASE | re.MULTILINE)
BUMP_FROM_TO_RE = re.compile(
    r"^(?:chore\(deps\):\s*|build\(deps\):\s*)?[Bb]ump\s+(?P<pkg>[A-Za-z0-9_./-]+)\s+from\s+(?P<old>[0-9A-Za-z_.+-]+)\s+to\s+(?P<new>[0-9A-Za-z_.+-]+)(?:\s+in\s+\S+)?$",
    re.IGNORECASE,
)
BUMP_GROUP_RE = re.compile(
    r"^(?:chore\(deps\):\s*|build\(deps\):\s*)?[Bb]ump\s+the\s+(?P<group>[A-Za-z0-9_.-]+)\s+group(?:\s+in\s+\S+)?\s+with\s+(?P<count>\d+)\s+updates?$",
    re.IGNORECASE,
)
BUMP_MULTI_RE = re.compile(
    r"^(?:chore\(deps\):\s*|build\(deps\):\s*)?[Bb]ump\s+(?P<pkg>[A-Za-z0-9_./-]+)\s+and\s+(?P<count>\d+)\s+others?(?:\s+in\s+\S+)?$",
    re.IGNORECASE,
)


def run_git(args: list[str]) -> str:
    result = subprocess.run(
        ["git", *args],
        check=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    return result.stdout.strip()


def resolve_commit_hash(ref: str) -> str:
    try:
        return run_git(["rev-parse", f"{ref}^{{commit}}"])
    except subprocess.CalledProcessError:
        return ""


def resolve_previous_tag(current_tag: str, target_ref: str) -> str | None:
    try:
        tags_output = run_git(["tag", "-l", "v*", "--merged", target_ref, "--sort=-version:refname"])
    except subprocess.CalledProcessError:
        tags_output = run_git(["tag", "-l", "v*", "--sort=-version:refname"])

    tags = [t.strip() for t in tags_output.splitlines() if t.strip()]
    is_prerelease = "-" in current_tag and current_tag.lower() != "nightly"

    found_current = current_tag not in tags
    for tag in tags:
        if tag == current_tag:
            found_current = True
            continue
        if not found_current:
            continue
        if not is_prerelease and "-" in tag:
            continue
        return tag

    return None


def restore_truncated_subject(subject: str, body: str) -> str:
    if "…" not in subject or not body:
        return subject
    first_body_line = next((line.strip() for line in body.splitlines() if line.strip()), "")
    if not first_body_line:
        return subject
    prefix = subject.split("…", 1)[0].strip()
    if prefix and first_body_line.startswith(prefix):
        return TRAILING_PR_RE.sub("", first_body_line).strip()
    if first_body_line.startswith("…"):
        return (prefix + first_body_line[1:]).strip()
    return subject


def collect_commits(rev_range: str) -> list[dict[str, str]]:
    log_output = run_git(["log", rev_range, "--pretty=format:%H%x1f%h%x1f%P%x1f%an%x1f%s%x1f%b%x1e"])
    if not log_output:
        return []

    raw_rows = []
    by_full: dict[str, dict] = {}

    for record in log_output.split("\x1e"):
        record = record.strip()
        if not record:
            continue
        parts = record.split("\x1f", 5)
        if len(parts) < 5:
            continue
        full_hash = parts[0].strip()
        short_hash = parts[1].strip()
        parents = [p for p in parts[2].split() if p]
        author = parts[3].strip()
        subject = parts[4].strip()
        body = parts[5].strip() if len(parts) > 5 else ""
        row = {
            "full": full_hash,
            "short": short_hash,
            "parents": parents,
            "author": author,
            "subject": subject,
            "body": body,
        }
        raw_rows.append(row)
        by_full[full_hash] = row

    mainline: set[str] = set()
    if raw_rows:
        cur = raw_rows[0]["full"]
        while cur and cur in by_full:
            mainline.add(cur)
            p = by_full[cur]["parents"]
            cur = p[0] if p else ""

    pr_by_commit: dict[str, str] = {}
    for row in raw_rows:
        m_pr = MERGE_PR_RE.match(row["subject"])
        if m_pr and len(row["parents"]) >= 2:
            pr_num = m_pr.group(1)
            cur = row["parents"][1]
            while cur and cur in by_full and cur not in mainline:
                pr_by_commit.setdefault(cur, pr_num)
                p = by_full[cur]["parents"]
                cur = p[0] if p else ""

    commits = []
    for row in raw_rows:
        if len(row["parents"]) > 1:
            if MERGE_PR_RE.match(row["subject"]) or MERGE_BRANCH_RE.match(row["subject"]):
                continue
        pr_num = pr_by_commit.get(row["full"])
        subject = row["subject"].strip()
        m_trailing = TRAILING_PR_RE.search(subject)
        if m_trailing:
            pr_num = pr_num or m_trailing.group(1)
            subject = subject[: m_trailing.start()].strip()

        subject = restore_truncated_subject(subject, row["body"])
        ref = f"#{pr_num}" if pr_num else f"`{row['short']}`"
        commits.append(
            {
                "short": row["short"],
                "author": row["author"],
                "subject": subject,
                "body": row["body"],
                "ref": ref,
            }
        )

    return commits


def classify_commits(commits: list[dict[str, str]]) -> dict[str, list[str]]:
    sections: dict[str, list[str]] = {
        "feat": [],
        "fix": [],
        "code": [],
        "deps": [],
    }
    seen: set[str] = set()

    dep_order: list[tuple[str, str]] = []
    dep_bumps: dict[str, dict] = {}
    dep_groups: dict[str, dict] = {}
    dep_other: list[str] = []

    for c in commits:
        subject = c["subject"]
        body = c.get("body", "")
        author = c["author"].lower()
        ref = c["ref"]

        is_dep = (
            "dependabot" in author
            or BUMP_FROM_TO_RE.match(subject) is not None
            or BUMP_GROUP_RE.match(subject) is not None
            or BUMP_MULTI_RE.match(subject) is not None
        )

        m_conv = CONVENTIONAL_RE.match(subject)
        if m_conv:
            c_type = m_conv.group("type").lower()
            c_scope = (m_conv.group("scope") or "").strip()
            c_desc = m_conv.group("desc").strip()
            is_breaking = bool(m_conv.group("breaking")) or bool(BREAKING_BODY_RE.search(body))
            if c_scope.lower() in {"deps", "dep", "dependencies"} or c_type == "deps":
                is_dep = True
        else:
            c_type = ""
            c_scope = ""
            c_desc = subject
            is_breaking = bool(BREAKING_BODY_RE.search(body))

        if is_dep:
            m_ft = BUMP_FROM_TO_RE.match(subject)
            if m_ft:
                pkg = m_ft.group("pkg")
                pkg_key = pkg.lower()
                old_v = m_ft.group("old")
                new_v = m_ft.group("new")
                if pkg_key not in dep_bumps:
                    dep_bumps[pkg_key] = {
                        "pkg": pkg,
                        "old": old_v,
                        "new": new_v,
                        "refs": [ref],
                    }
                    dep_order.append(("pkg", pkg_key))
                else:
                    dep_bumps[pkg_key]["old"] = old_v
                    if ref not in dep_bumps[pkg_key]["refs"]:
                        dep_bumps[pkg_key]["refs"].append(ref)
                continue

            m_grp = BUMP_GROUP_RE.match(subject)
            if m_grp:
                grp = m_grp.group("group")
                grp_key = grp.lower()
                cnt = int(m_grp.group("count"))
                if grp_key not in dep_groups:
                    dep_groups[grp_key] = {
                        "group": grp,
                        "count": cnt,
                        "refs": [ref],
                    }
                    dep_order.append(("group", grp_key))
                else:
                    dep_groups[grp_key]["count"] += cnt
                    if ref not in dep_groups[grp_key]["refs"]:
                        dep_groups[grp_key]["refs"].append(ref)
                continue

            m_multi = BUMP_MULTI_RE.match(subject)
            if m_multi:
                pkg = m_multi.group("pkg")
                cnt = m_multi.group("count")
                key = f"dep-multi:{pkg.lower()}:{cnt}:{ref}"
                if key not in seen:
                    seen.add(key)
                    dep_other.append(f"- **{pkg}** (+{cnt} paket) ({ref})")
                    dep_order.append(("other", str(len(dep_other) - 1)))
                continue

            key = f"dep-raw:{c_desc.lower()}"
            if key not in seen:
                seen.add(key)
                dep_other.append(f"- {c_desc} ({ref})")
                dep_order.append(("other", str(len(dep_other) - 1)))
            continue

        if c_type in {"feat", "feature"}:
            bucket = "feat"
        elif c_type in {"fix", "bugfix", "hotfix"}:
            bucket = "fix"
        else:
            bucket = "code"

        label = c_scope or (c_type if bucket == "code" and c_type else "")
        key = f"{bucket}:{label.lower()}:{c_desc.lower()}"
        if key in seen:
            continue
        seen.add(key)

        prefix = "**[BREAKING]** " if is_breaking else ""
        if label:
            sections[bucket].append(f"- **{label}**: {prefix}{c_desc} ({ref})")
        else:
            sections[bucket].append(f"- {prefix}{c_desc} ({ref})")

    for kind, key in dep_order:
        if kind == "pkg":
            info = dep_bumps[key]
            refs_str = ", ".join(reversed(info["refs"]))
            sections["deps"].append(f"- **{info['pkg']}**: {info['old']} → {info['new']} ({refs_str})")
        elif kind == "group":
            info = dep_groups[key]
            refs_str = ", ".join(reversed(info["refs"]))
            sections["deps"].append(f"- **{info['group']} group**: {info['count']} update ({refs_str})")
        elif kind == "other":
            sections["deps"].append(dep_other[int(key)])

    return sections


def render_markdown(
    repo: str,
    current_tag: str,
    prev_tag: str | None,
    sections: dict[str, list[str]],
    nightly_header: str | None = None,
    compare_target: str | None = None,
) -> str:
    headings = [
        ("feat", "### 🚀 Yenilikler"),
        ("fix", "### 🐛 Hata Düzeltmeleri"),
        ("code", "### 🔧 Kod & Altyapı"),
        ("deps", "### 📦 Bağımlılıklar"),
    ]

    blocks: list[str] = []
    if nightly_header:
        blocks.append(nightly_header)

    has_section = False
    for key, title in headings:
        items = sections.get(key, [])
        if items:
            has_section = True
            blocks.append(f"{title}\n" + "\n".join(items))

    if not has_section:
        blocks.append("### 🔧 Kod & Altyapı\n- Sürüm hazırlığı ve iç iyileştirmeler")

    rhs = compare_target or current_tag
    if prev_tag:
        blocks.append(f"**Full Changelog**: https://github.com/{repo}/compare/{prev_tag}...{rhs}")
    else:
        blocks.append(f"**Full Changelog**: https://github.com/{repo}/commits/{rhs}")

    return "\n\n".join(blocks) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--tag", required=True)
    parser.add_argument("--prev-tag", default=None)
    parser.add_argument("--target", default=None)
    parser.add_argument("--repo", default=DEFAULT_REPO)
    parser.add_argument("--nightly", action="store_true")
    parser.add_argument("--output", default=None)
    args = parser.parse_args()

    is_nightly = args.nightly or args.tag.lower() == "nightly"
    target_ref = args.target or ("HEAD" if is_nightly else args.tag)
    prev_tag = args.prev_tag or resolve_previous_tag(args.tag, target_ref)

    nightly_header = None
    compare_target = None

    if is_nightly:
        short_sha = run_git(["rev-parse", "--short", target_ref])
        commit_date = run_git(["show", "-s", "--format=%cs", target_ref])
        compare_target = short_sha
        header_lines = [
            f"Etiketsiz son `main` geliştirme derlemesi (`{short_sha}` • `{commit_date}`).",
            f"Stabil sürüm için [`{prev_tag or 'latest'}`](https://github.com/{args.repo}/releases/latest) sürümüne bakın.",
        ]
        if prev_tag and resolve_commit_hash(prev_tag) == resolve_commit_hash(target_ref):
            header_lines.append(f"\n_Not: Bu derleme son stabil sürüm (`{prev_tag}`) ile aynı commit üzerindedir._")
            older_tag = resolve_previous_tag(prev_tag, prev_tag)
            rev_range = f"{older_tag}..{target_ref}" if older_tag else target_ref
            prev_tag = older_tag
        else:
            rev_range = f"{prev_tag}..{target_ref}" if prev_tag else target_ref
        nightly_header = "\n".join(header_lines)
    else:
        rev_range = f"{prev_tag}..{target_ref}" if prev_tag else target_ref

    commits = collect_commits(rev_range)
    sections = classify_commits(commits)
    markdown = render_markdown(
        args.repo,
        args.tag,
        prev_tag,
        sections,
        nightly_header=nightly_header,
        compare_target=compare_target,
    )

    if args.output:
        out_path = pathlib.Path(args.output)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(markdown, encoding="utf-8")
    else:
        sys.stdout.write(markdown)

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
