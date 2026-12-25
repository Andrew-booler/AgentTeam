#!/usr/bin/env python3
"""只读文档一致性检查。

扫描根 README 与 docs/ 下的 Markdown，校验相对链接、锚点、提交号、
ADR 索引一致性、裸写决策编号与需求编号引用。默认全量扫描，历史遗留
违规只能通过显式基线文件登记。

用法与检查口径见 scripts/README.md。

退出码：0 = 通过；1 = 存在未登记违规；2 = 脚本或环境错误。
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Iterable
from urllib.parse import unquote

RULE_TITLES = {
    "link": "相对链接",
    "anchor": "锚点",
    "commit": "提交号",
    "adr-index": "ADR 索引",
    "bare-id": "编号写法",
    "requirement": "需求引用",
}

BASELINE_REQUIRED_KEYS = ("rule", "path", "values", "reason", "owner")

LINK_RE = re.compile(r"\[[^\]\n]*\]\(\s*<?([^)\s>]*)>?(?:\s+\"[^\"]*\")?\s*\)")
INLINE_CODE_RE = re.compile(r"(`+)(.+?)\1")
FENCE_RE = re.compile(r"(`{3,}|~{3,})")
HEADING_RE = re.compile(r"^\s{0,3}(#{1,6})\s+(.*?)\s*#*\s*$")
URL_RE = re.compile(r"(?:https?|mailto):[^\s<>)\]]+")
COMMIT_RE = re.compile(r"(?<![0-9A-Za-z_\-/#])([0-9a-f]{7,40})(?![0-9A-Za-z_\-])")
BARE_ID_RE = re.compile(r"(?<![0-9A-Za-z_\-#\[])D(\d{1,2})(?![0-9A-Za-z])")
REQ_RE = re.compile(r"(?<![0-9A-Za-z_\-#\[])([RNO])(\d{1,3})(?![0-9A-Za-z])")
ADR_ROW_RE = re.compile(r"^\|\s*\[ADR-(\d{4})\]\(([^)]+)\)\s*\|([^|]*)\|")
ADR_FILE_RE = re.compile(r"^(\d{4})-(.+)\.md$")


class CheckError(RuntimeError):
    """脚本或环境错误，对应退出码 2。"""


@dataclass(frozen=True)
class Violation:
    rule: str
    path: str
    line: int
    message: str
    value: str


@dataclass
class RuleResult:
    rule: str
    checked: int = 0
    violations: list[Violation] = field(default_factory=list)
    suppressed: list[Violation] = field(default_factory=list)
    notes: list[str] = field(default_factory=list)

    @property
    def title(self) -> str:
        return RULE_TITLES[self.rule]


@dataclass
class BaselineEntry:
    rule: str
    path: str
    values: dict[str, int]
    reason: str
    owner: str
    used: dict[str, int] = field(default_factory=dict)

    def remaining(self) -> dict[str, int]:
        return {
            value: limit - self.used.get(value, 0)
            for value, limit in self.values.items()
            if limit - self.used.get(value, 0) > 0
        }


# ---------------------------------------------------------------- 文本预处理


def _blank(chunk: str) -> str:
    """用空格替换内容但保留换行，保证行号不变。"""
    return "".join("\n" if ch == "\n" else " " for ch in chunk)


def mask_fenced(text: str) -> str:
    """将围栏代码块内容替换为空白。"""
    out: list[str] = []
    fence: str | None = None
    for line in text.splitlines(keepends=True):
        stripped = line.lstrip()
        match = FENCE_RE.match(stripped)
        if fence is None:
            if match:
                fence = match.group(1)[0] * 3
                out.append(_blank(line))
            else:
                out.append(line)
            continue
        out.append(_blank(line))
        if stripped.startswith(fence) and stripped.strip().strip(fence[0]) == "":
            fence = None
    return "".join(out)


def mask_inline_code(text: str) -> str:
    """将行内代码替换为空白。"""
    return INLINE_CODE_RE.sub(lambda m: _blank(m.group(0)), text)


def mask_urls(text: str) -> str:
    """将 URL 替换为空白，避免 URL 路径里的十六进制串被当作提交号。"""
    return URL_RE.sub(lambda m: _blank(m.group(0)), text)


def line_of(text: str, index: int) -> int:
    return text.count("\n", 0, index) + 1


def read_text(path: Path) -> str:
    # 统一按 UTF-8 读取并去掉 BOM，行号不受影响。
    return path.read_text(encoding="utf-8-sig")


# ---------------------------------------------------------------- 锚点


def slugify(text: str) -> str:
    """按 GitHub 标题锚点规则生成 slug。"""
    value = text
    value = re.sub(r"!\[[^\]]*\]\([^)]*\)", " ", value)
    value = re.sub(r"\[([^\]]*)\]\([^)]*\)", r"\1", value)
    value = value.replace("`", "").replace("*", "")
    value = value.strip().lower()
    value = re.sub(r"[^\w\s-]", "", value, flags=re.UNICODE)
    value = value.strip()
    return re.sub(r"\s", "-", value)


def heading_slugs(text: str) -> set[str]:
    """收集文件中所有标题锚点，重复标题按 GitHub 规则追加 -1、-2。"""
    slugs: set[str] = set()
    seen: dict[str, int] = {}
    for line in mask_fenced(text).splitlines():
        match = HEADING_RE.match(line)
        if not match:
            continue
        base = slugify(match.group(2))
        if not base:
            continue
        if base in seen:
            seen[base] += 1
            slugs.add(f"{base}-{seen[base]}")
        else:
            seen[base] = 0
            slugs.add(base)
    return slugs


# ---------------------------------------------------------------- 文件与链接


def doc_files(root: Path) -> list[Path]:
    files: list[Path] = []
    readme = root / "README.md"
    if readme.is_file():
        files.append(readme)
    docs = root / "docs"
    if docs.is_dir():
        files.extend(sorted(p for p in docs.rglob("*.md") if p.is_file()))
    return sorted(set(files))


def rel(root: Path, path: Path) -> str:
    return path.relative_to(root).as_posix()


def check_links(root: Path, files: Iterable[Path]) -> tuple[RuleResult, RuleResult]:
    link_result = RuleResult("link")
    anchor_result = RuleResult("anchor")
    slug_cache: dict[Path, set[str]] = {}

    for path in files:
        text = mask_inline_code(mask_fenced(read_text(path)))
        for match in LINK_RE.finditer(text):
            target = match.group(1).strip()
            if not target:
                continue
            if re.match(r"^(https?:|mailto:)", target, re.IGNORECASE):
                continue
            if target == "#":
                # 单独的 # 是占位符，不指向任何文件或锚点。
                continue
            link_result.checked += 1
            file_part, _, anchor = target.partition("#")
            line = line_of(text, match.start())

            if file_part:
                decoded = unquote(file_part)
                resolved = (path.parent / decoded).resolve()
                try:
                    resolved.relative_to(root)
                except ValueError:
                    link_result.violations.append(
                        Violation(
                            "link",
                            rel(root, path),
                            line,
                            f"链接越出仓库范围：{target}",
                            target,
                        )
                    )
                    continue
                if not resolved.exists():
                    link_result.violations.append(
                        Violation(
                            "link",
                            rel(root, path),
                            line,
                            f"相对链接指向的文件或目录不存在：{target}",
                            target,
                        )
                    )
                    continue
                target_path = resolved
            else:
                target_path = path

            if not anchor:
                continue
            if target_path.suffix.lower() != ".md" or not target_path.is_file():
                continue
            anchor_result.checked += 1
            decoded_anchor = unquote(anchor)
            if target_path not in slug_cache:
                slug_cache[target_path] = heading_slugs(read_text(target_path))
            if decoded_anchor not in slug_cache[target_path]:
                anchor_result.violations.append(
                    Violation(
                        "anchor",
                        rel(root, path),
                        line,
                        f"锚点在目标文件中不存在：{target}",
                        target,
                    )
                )
    return link_result, anchor_result


# ---------------------------------------------------------------- 提交号


class CommitResolver:
    def __init__(self, root: Path) -> None:
        self.root = root
        self.cache: dict[str, bool] = {}
        self.shallow = False
        proc = subprocess.run(
            ["git", "-C", str(root), "rev-parse", "--is-shallow-repository"],
            capture_output=True,
            text=True,
            check=False,
        )
        self.shallow = proc.stdout.strip() == "true"

    def resolves(self, sha: str) -> bool:
        if sha not in self.cache:
            proc = subprocess.run(
                ["git", "-C", str(self.root), "cat-file", "-e", f"{sha}^{{commit}}"],
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                check=False,
            )
            self.cache[sha] = proc.returncode == 0
        return self.cache[sha]


def check_commits(root: Path, files: Iterable[Path]) -> RuleResult:
    result = RuleResult("commit")
    resolver = CommitResolver(root)
    if resolver.shallow:
        result.notes.append(
            "当前仓库为浅克隆，历史提交对象不在本地库中；"
            "历史文档里的提交号只能登记基线，完整克隆后应复核"
        )
    for path in files:
        text = mask_urls(mask_fenced(read_text(path)))
        for match in COMMIT_RE.finditer(text):
            token = match.group(1)
            # 纯数字串通常是普通数值（如 2097152），不是提交号。
            if not re.search(r"[a-f]", token):
                continue
            result.checked += 1
            if resolver.resolves(token):
                continue
            result.violations.append(
                Violation(
                    "commit",
                    rel(root, path),
                    line_of(text, match.start()),
                    f"提交号无法解析为提交对象：{token}",
                    token,
                )
            )
    return result


# ---------------------------------------------------------------- ADR 索引


def _strip_markup(text: str) -> str:
    return text.replace("`", "").replace("*", "").strip()


def check_adr_index(root: Path) -> RuleResult:
    result = RuleResult("adr-index")
    adr_dir = root / "docs" / "adr"
    index_file = adr_dir / "README.md"
    if not adr_dir.is_dir() or not index_file.is_file():
        raise CheckError("缺少 docs/adr/ 或 docs/adr/README.md，无法校验 ADR 索引")

    index_text = read_text(index_file)
    rows: dict[str, tuple[str, str, int]] = {}
    for lineno, line in enumerate(index_text.splitlines(), start=1):
        match = ADR_ROW_RE.match(line)
        if not match:
            continue
        number, link, title = match.group(1), match.group(2), _strip_markup(match.group(3))
        if number in rows:
            result.violations.append(
                Violation(
                    "adr-index",
                    "docs/adr/README.md",
                    lineno,
                    f"索引中 ADR-{number} 重复登记",
                    f"{number}:duplicate",
                )
            )
            continue
        rows[number] = (link, title, lineno)

    files: dict[str, Path] = {}
    for path in sorted(adr_dir.glob("*.md")):
        if path.name == "README.md":
            continue
        match = ADR_FILE_RE.match(path.name)
        if not match:
            result.violations.append(
                Violation(
                    "adr-index",
                    rel(root, path),
                    1,
                    f"ADR 文件名不符合 NNNN-短名.md：{path.name}",
                    f"{path.name}:naming",
                )
            )
            continue
        if match.group(1) in files:
            result.violations.append(
                Violation(
                    "adr-index",
                    rel(root, path),
                    1,
                    f"ADR 编号 {match.group(1)} 对应多个文件：{files[match.group(1)].name} 与 {path.name}",
                    f"{match.group(1)}:duplicate-file",
                )
            )
            continue
        files[match.group(1)] = path
    result.checked = len(files)

    for number, path in sorted(files.items()):
        if number not in rows:
            result.violations.append(
                Violation(
                    "adr-index",
                    "docs/adr/README.md",
                    1,
                    f"ADR-{number}（{path.name}）未登记在索引",
                    f"{number}:missing-row",
                )
            )
            continue
        link, title, lineno = rows[number]
        if Path(link).name != path.name:
            result.violations.append(
                Violation(
                    "adr-index",
                    "docs/adr/README.md",
                    lineno,
                    f"索引中 ADR-{number} 的链接指向 {link}，实际文件为 {path.name}",
                    f"{number}:link",
                )
            )
        first_lines = read_text(path).splitlines()
        first_line = first_lines[0] if first_lines else ""
        heading = re.sub(r"^#+\s*", "", first_line).strip()
        expected_prefix = f"ADR-{number}"
        if not heading.startswith(expected_prefix):
            result.violations.append(
                Violation(
                    "adr-index",
                    rel(root, path),
                    1,
                    f"ADR 文件标题未以 {expected_prefix} 开头：{heading}",
                    f"{number}:heading",
                )
            )
        else:
            file_title = _strip_markup(heading[len(expected_prefix) :])
            if file_title != title:
                result.violations.append(
                    Violation(
                        "adr-index",
                        "docs/adr/README.md",
                        lineno,
                        f"索引标题与 ADR-{number} 文件标题不一致：索引“{title}”，文件“{file_title}”",
                        f"{number}:title",
                    )
                )

    for number, (_, _, lineno) in sorted(rows.items()):
        if number not in files:
            result.violations.append(
                Violation(
                    "adr-index",
                    "docs/adr/README.md",
                    lineno,
                    f"索引登记了 ADR-{number}，但没有对应文件",
                    f"{number}:missing-file",
                )
            )

    numbers = sorted(int(n) for n in set(rows) | set(files))
    if numbers:
        expected = list(range(1, numbers[-1] + 1))
        missing = [n for n in expected if n not in numbers]
        for number in missing:
            result.violations.append(
                Violation(
                    "adr-index",
                    "docs/adr/README.md",
                    1,
                    f"ADR 编号不连续，缺少 {number:04d}",
                    f"{number:04d}:gap",
                )
            )
    if len(rows) != len(files):
        result.violations.append(
            Violation(
                "adr-index",
                "docs/adr/README.md",
                1,
                f"索引条数（{len(rows)}）与实际 ADR 文件数（{len(files)}）不一致",
                "count:mismatch",
            )
        )
    return result


# ---------------------------------------------------------------- 编号写法


def check_bare_ids(root: Path, files: Iterable[Path]) -> RuleResult:
    result = RuleResult("bare-id")
    for path in files:
        text = mask_fenced(read_text(path))
        result.checked += 1
        for match in BARE_ID_RE.finditer(text):
            token = match.group(0)
            result.violations.append(
                Violation(
                    "bare-id",
                    rel(root, path),
                    line_of(text, match.start()),
                    f"裸写编号 {token}，应写“决策-{token}”或“缺陷-{token}”",
                    token,
                )
            )
    return result


# ---------------------------------------------------------------- 需求引用


def defined_requirement_ids(root: Path) -> set[str] | None:
    source = root / "docs" / "需求说明.md"
    if not source.is_file():
        return None
    text = mask_fenced(read_text(source))
    return {m.group(0) for m in REQ_RE.finditer(text)}


def check_requirements(root: Path, files: Iterable[Path]) -> RuleResult:
    result = RuleResult("requirement")
    defined = defined_requirement_ids(root)
    if defined is None:
        result.notes.append("未找到 docs/需求说明.md，跳过需求引用校验")
        return result
    for path in files:
        text = mask_fenced(read_text(path))
        for match in REQ_RE.finditer(text):
            token = match.group(0)
            result.checked += 1
            if token in defined:
                continue
            result.violations.append(
                Violation(
                    "requirement",
                    rel(root, path),
                    line_of(text, match.start()),
                    f"需求编号 {token} 未在 docs/需求说明.md 中定义",
                    token,
                )
            )
    return result


# ---------------------------------------------------------------- 基线


def load_baseline(path: Path | None, explicit: bool) -> list[BaselineEntry]:
    if path is None:
        return []
    if not path.is_file():
        if explicit:
            raise CheckError(f"基线文件不存在：{path}")
        return []
    try:
        payload = json.loads(path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        raise CheckError(f"基线文件不是合法 JSON：{path}（{exc}）") from exc
    if not isinstance(payload, dict) or not isinstance(payload.get("entries"), list):
        raise CheckError(f"基线文件缺少 entries 数组：{path}")
    entries: list[BaselineEntry] = []
    seen: set[tuple[str, str]] = set()
    for position, raw in enumerate(payload["entries"], start=1):
        if not isinstance(raw, dict):
            raise CheckError(f"基线第 {position} 条不是对象")
        missing = [key for key in BASELINE_REQUIRED_KEYS if not raw.get(key)]
        if missing:
            raise CheckError(f"基线第 {position} 条缺少字段：{', '.join(missing)}")
        rule = str(raw["rule"])
        if rule not in RULE_TITLES:
            raise CheckError(f"基线第 {position} 条规则未知：{rule}")
        values = raw["values"]
        if not isinstance(values, dict) or not values:
            raise CheckError(f"基线第 {position} 条 values 必须是非空对象")
        limits: dict[str, int] = {}
        for value, limit in values.items():
            if not isinstance(limit, int) or isinstance(limit, bool) or limit < 1:
                raise CheckError(f"基线第 {position} 条 values.{value} 必须为正整数")
            limits[str(value)] = limit
        key = (rule, str(raw["path"]).replace("\\", "/"))
        if key in seen:
            raise CheckError(f"基线第 {position} 条与前面的条目重复：{key[0]} {key[1]}")
        seen.add(key)
        entries.append(
            BaselineEntry(
                rule=rule,
                path=str(raw["path"]).replace("\\", "/"),
                values=limits,
                reason=str(raw["reason"]),
                owner=str(raw["owner"]),
            )
        )
    return entries


def apply_baseline(
    results: list[RuleResult], entries: list[BaselineEntry]
) -> list[BaselineEntry]:
    index: dict[tuple[str, str], BaselineEntry] = {
        (entry.rule, entry.path): entry for entry in entries
    }
    for result in results:
        remaining: list[Violation] = []
        for violation in result.violations:
            entry = index.get((violation.rule, violation.path))
            if entry is None:
                remaining.append(violation)
                continue
            limit = entry.values.get(violation.value, 0)
            used = entry.used.get(violation.value, 0)
            if used < limit:
                entry.used[violation.value] = used + 1
                result.suppressed.append(violation)
            else:
                remaining.append(violation)
        result.violations = remaining
    return [entry for entry in entries if entry.remaining()]


# ---------------------------------------------------------------- 主流程


def run_checks(root: Path) -> list[RuleResult]:
    files = doc_files(root)
    if not files:
        raise CheckError(f"未找到任何 Markdown 文档：{root}")
    link_result, anchor_result = check_links(root, files)
    return [
        link_result,
        anchor_result,
        check_commits(root, files),
        check_adr_index(root),
        check_bare_ids(root, files),
        check_requirements(root, files),
    ]


def ensure_environment(root: Path) -> None:
    if not (root / ".git").exists():
        raise CheckError(f"不是 git 仓库，无法校验提交号：{root}")
    try:
        proc = subprocess.run(
            ["git", "-C", str(root), "rev-parse", "--git-dir"],
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
            check=False,
        )
    except FileNotFoundError as exc:
        raise CheckError("未找到 git 命令，无法校验提交号") from exc
    if proc.returncode != 0:
        raise CheckError(f"git 无法识别仓库：{root}")


def format_text(
    root: Path,
    results: list[RuleResult],
    entries: list[BaselineEntry],
    unused: list[BaselineEntry],
    verbose: bool,
) -> str:
    lines: list[str] = [f"文档一致性检查：{root}"]
    total_checked = sum(r.checked for r in results)
    for result in results:
        bad = len(result.violations)
        killed = len(result.suppressed)
        status = "通过" if bad == 0 else "失败"
        detail = f"{status}｜检查 {result.checked} 项｜违规 {bad}｜基线豁免 {killed}"
        lines.append(f"[{result.rule}] {result.title}：{detail}")
        for item in result.violations:
            lines.append(f"    {item.path}:{item.line}: {item.message}")
        for note in result.notes:
            lines.append(f"    说明：{note}")
        if verbose:
            touched = {item.path for item in result.violations} | {
                item.path for item in result.suppressed
            }
            passed = [rel(root, path) for path in doc_files(root) if rel(root, path) not in touched]
            if passed:
                lines.append(f"    通过文件：{'、'.join(passed)}")
            for item in result.suppressed:
                lines.append(
                    f"    基线：{item.path}:{item.line}: {item.message}（{item.value}）"
                )
    for entry in unused:
        stale = "、".join(f"{value}（允许 {limit} 次）" for value, limit in entry.remaining().items())
        lines.append(
            f"[警告] 基线条目未被完全命中：{entry.rule} {entry.path} {stale}"
        )
    violations = sum(len(r.violations) for r in results)
    suppressed = sum(len(r.suppressed) for r in results)
    lines.append(
        f"摘要：检查 {total_checked} 项，违规 {violations}，基线豁免 {suppressed}，"
        f"基线条目 {len(entries)}"
    )
    lines.append("结论：" + ("通过" if violations == 0 else "存在未登记违规"))
    return "\n".join(lines)


def format_json(
    root: Path, results: list[RuleResult], entries: list[BaselineEntry], unused: list[BaselineEntry]
) -> str:
    violations = sum(len(r.violations) for r in results)
    payload = {
        "root": str(root),
        "ok": violations == 0,
        "summary": {
            "checked": sum(r.checked for r in results),
            "violations": violations,
            "suppressed": sum(len(r.suppressed) for r in results),
            "baseline_entries": len(entries),
            "unused_baseline_entries": len(unused),
        },
        "rules": [
            {
                "id": result.rule,
                "title": result.title,
                "checked": result.checked,
                "violations": [asdict(item) for item in result.violations],
                "suppressed": [asdict(item) for item in result.suppressed],
                "notes": result.notes,
            }
            for result in results
        ],
        "unused_baseline": [
            {
                "rule": entry.rule,
                "path": entry.path,
                "remaining": entry.remaining(),
                "reason": entry.reason,
                "owner": entry.owner,
            }
            for entry in unused
        ],
    }
    return json.dumps(payload, ensure_ascii=False, indent=2)


def parse_args(argv: list[str] | None) -> argparse.Namespace:
    parser = argparse.ArgumentParser(
        description="只读检查 docs/ 与根 README 的文档一致性。",
    )
    parser.add_argument("--root", default=None, help="仓库根目录，默认取脚本上级目录")
    parser.add_argument(
        "--baseline",
        default=None,
        help="基线文件路径，默认 <root>/scripts/docs_check_baseline.json",
    )
    parser.add_argument("--verbose", action="store_true", help="列出通过项与基线豁免明细")
    parser.add_argument("--json", action="store_true", help="输出机器可读 JSON")
    return parser.parse_args(argv)


def main(argv: list[str] | None = None) -> int:
    args = parse_args(argv)
    try:
        root = (
            Path(args.root).resolve()
            if args.root
            else Path(__file__).resolve().parent.parent
        )
        if not root.is_dir():
            raise CheckError(f"根目录不存在：{root}")
        default_baseline = root / "scripts" / "docs_check_baseline.json"
        baseline_path = (
            Path(args.baseline).resolve() if args.baseline else default_baseline
        )
        entries = load_baseline(baseline_path, explicit=bool(args.baseline))
        ensure_environment(root)
        results = run_checks(root)
        unused = apply_baseline(results, entries)
    except CheckError as exc:
        print(f"错误：{exc}", file=sys.stderr)
        return 2
    except (OSError, subprocess.SubprocessError) as exc:
        print(f"环境错误：{exc}", file=sys.stderr)
        return 2

    if args.json:
        print(format_json(root, results, entries, unused))
    else:
        print(format_text(root, results, entries, unused, args.verbose))
    return 0 if all(not result.violations for result in results) else 1


if __name__ == "__main__":
    sys.exit(main())
