#!/usr/bin/env python3
"""docs_check.py 的自测：用临时目录夹具覆盖六类规则与基线行为。

运行：python3 -m unittest discover -s scripts/tests -v
"""

from __future__ import annotations

import json
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parents[1] / "docs_check.py"


class DocsCheckTest(unittest.TestCase):
    def setUp(self) -> None:
        self._tmp = tempfile.TemporaryDirectory()
        self.root = Path(self._tmp.name) / "repo"
        self.root.mkdir()
        self.write(
            "README.md",
            "# 示例项目\n\n[文档索引](docs/README.md)\n",
        )
        self.write(
            "docs/README.md",
            "# 文档索引\n\n- [示例](sample.md)\n- [需求说明](需求说明.md)\n- [ADR 索引](adr/README.md)\n",
        )
        self.write(
            "docs/sample.md",
            "# 示例\n\n"
            "引用需求 R1 与 N1。\n\n"
            "## 第一节\n\n"
            "[回到顶部](#示例)\n\n"
            "```markdown\n[代码块内链接](不存在.md)\n```\n\n"
            "行内代码 `[也不检查](不存在.md)` 与占位链接 [空](#)。\n\n"
            "方括号引用键 [D1] 与 [R9] 不是编号引用。\n",
        )
        self.write(
            "docs/需求说明.md",
            "# 需求说明\n\n"
            "| 编号 | 需求 | 验收口径 |\n|---|---|---|\n"
            "| R1 | 示例功能 | 可验收 |\n"
            "| N1 | 本地可用 | 无需联网 |\n"
            "| O1 | 示例开放项 | 待定 |\n",
        )
        self.write(
            "docs/adr/README.md",
            "# 架构决策记录\n\n"
            "| 编号 | 决策 | 结论 | 状态 |\n|---|---|---|---|\n"
            "| [ADR-0001](0001-demo.md) | 演示决策 | 采用 | 已采纳 |\n",
        )
        self.write("docs/adr/0001-demo.md", "# ADR-0001 演示决策\n\n> 状态：已采纳\n")
        self.git("init", "-q", "-b", "main")
        self.git("config", "user.name", "docs-check-test")
        self.git("config", "user.email", "docs-check-test@example.com")
        self.git("add", "-A")
        self.git("commit", "-q", "-m", "初始化夹具")
        short = self.git("rev-parse", "--short", "HEAD").strip()
        self.append("docs/sample.md", f"\n提交 {short} 已合入。\n")

    def tearDown(self) -> None:
        self._tmp.cleanup()

    # ------------------------------------------------------------ 工具方法

    def write(self, relpath: str, content: str) -> Path:
        path = self.root / relpath
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(content, encoding="utf-8")
        return path

    def append(self, relpath: str, content: str) -> None:
        path = self.root / relpath
        with path.open("a", encoding="utf-8") as handle:
            handle.write(content)

    def git(self, *args: str) -> str:
        proc = subprocess.run(
            ["git", "-C", str(self.root), *args],
            capture_output=True,
            text=True,
            check=True,
        )
        return proc.stdout

    def run_check(self, *args: str) -> subprocess.CompletedProcess[str]:
        return subprocess.run(
            [sys.executable, str(SCRIPT), "--root", str(self.root), "--json", *args],
            capture_output=True,
            text=True,
            check=False,
        )

    def rule(self, payload: dict, rule_id: str) -> dict:
        for item in payload["rules"]:
            if item["id"] == rule_id:
                return item
        self.fail(f"输出中缺少规则 {rule_id}")

    def baseline(self, entries: list[dict]) -> Path:
        path = self.root / "baseline.json"
        path.write_text(
            json.dumps({"version": 1, "entries": entries}, ensure_ascii=False),
            encoding="utf-8",
        )
        return path

    # ------------------------------------------------------------ 用例

    def test_all_pass(self) -> None:
        proc = self.run_check()
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        self.assertTrue(payload["ok"])
        self.assertEqual(payload["summary"]["violations"], 0)
        for item in payload["rules"]:
            self.assertEqual(item["violations"], [], item["id"])

    def test_dead_relative_link(self) -> None:
        self.append("docs/sample.md", "\n[缺失文档](missing.md)\n")
        proc = self.run_check()
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        violations = self.rule(payload, "link")["violations"]
        self.assertEqual(len(violations), 1)
        self.assertEqual(violations[0]["path"], "docs/sample.md")

    def test_dead_anchor(self) -> None:
        self.append("docs/sample.md", "\n[坏锚点](sample.md#不存在的标题)\n")
        proc = self.run_check()
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        violations = self.rule(payload, "anchor")["violations"]
        self.assertEqual(len(violations), 1)

    def test_unresolvable_commit(self) -> None:
        self.append("docs/sample.md", "\n提交 deadbeef 未合入。\n")
        proc = self.run_check()
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        violations = self.rule(payload, "commit")["violations"]
        self.assertEqual(len(violations), 1)
        self.assertEqual(violations[0]["value"], "deadbeef")

    def test_adr_index_mismatch(self) -> None:
        self.write("docs/adr/0002-extra.md", "# ADR-0002 额外决策\n")
        proc = self.run_check()
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        violations = self.rule(payload, "adr-index")["violations"]
        self.assertTrue(
            any(item["value"] == "0002:missing-row" for item in violations), violations
        )
        self.assertTrue(
            any("不一致" in item["message"] for item in violations), violations
        )

    def test_adr_index_title_mismatch(self) -> None:
        self.write(
            "docs/adr/README.md",
            "# 架构决策记录\n\n"
            "| 编号 | 决策 | 结论 | 状态 |\n|---|---|---|---|\n"
            "| [ADR-0001](0001-demo.md) | 另一个标题 | 采用 | 已采纳 |\n",
        )
        proc = self.run_check()
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        violations = self.rule(payload, "adr-index")["violations"]
        self.assertTrue(
            any(item["value"] == "0001:title" for item in violations), violations
        )

    def test_bare_decision_id(self) -> None:
        self.write("docs/new-page.md", "# 新页面\n\n见 D1 与 决策-D2。\n")
        proc = self.run_check()
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        violations = self.rule(payload, "bare-id")["violations"]
        self.assertEqual([item["value"] for item in violations], ["D1"])

    def test_undefined_requirement(self) -> None:
        self.write("docs/new-page.md", "# 新页面\n\n见 R99 与 R1。\n")
        proc = self.run_check()
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        violations = self.rule(payload, "requirement")["violations"]
        self.assertEqual([item["value"] for item in violations], ["R99"])

    def test_baseline_suppresses_known_violation(self) -> None:
        self.write("docs/new-page.md", "# 新页面\n\n见 D1。\n")
        baseline = self.baseline(
            [
                {
                    "rule": "bare-id",
                    "path": "docs/new-page.md",
                    "values": {"D1": 1},
                    "reason": "历史文档不回改",
                    "owner": "测试",
                }
            ]
        )
        proc = self.run_check("--baseline", str(baseline))
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        self.assertEqual(payload["summary"]["violations"], 0)
        self.assertEqual(payload["summary"]["suppressed"], 1)

    def test_baseline_still_fails_on_new_occurrence(self) -> None:
        self.write("docs/new-page.md", "# 新页面\n\n见 D1。\n")
        baseline = self.baseline(
            [
                {
                    "rule": "bare-id",
                    "path": "docs/new-page.md",
                    "values": {"D1": 1},
                    "reason": "历史文档不回改",
                    "owner": "测试",
                }
            ]
        )
        self.append("docs/new-page.md", "\n再看 D1。\n")
        proc = self.run_check("--baseline", str(baseline))
        self.assertEqual(proc.returncode, 1, proc.stderr + proc.stdout)
        payload = json.loads(proc.stdout)
        self.assertEqual(self.rule(payload, "bare-id")["violations"][0]["value"], "D1")

    def test_missing_explicit_baseline_is_environment_error(self) -> None:
        proc = self.run_check("--baseline", str(self.root / "nope.json"))
        self.assertEqual(proc.returncode, 2)
        self.assertIn("基线文件不存在", proc.stderr)

    def test_malformed_baseline_is_environment_error(self) -> None:
        path = self.root / "broken.json"
        path.write_text("{不是 JSON", encoding="utf-8")
        proc = self.run_check("--baseline", str(path))
        self.assertEqual(proc.returncode, 2)
        self.assertIn("基线文件", proc.stderr)

    def test_verbose_lists_suppressed_items(self) -> None:
        self.write("docs/new-page.md", "# 新页面\n\n见 D1。\n")
        baseline = self.baseline(
            [
                {
                    "rule": "bare-id",
                    "path": "docs/new-page.md",
                    "values": {"D1": 1},
                    "reason": "历史文档不回改",
                    "owner": "测试",
                }
            ]
        )
        proc = subprocess.run(
            [
                sys.executable,
                str(SCRIPT),
                "--root",
                str(self.root),
                "--baseline",
                str(baseline),
                "--verbose",
            ],
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)
        self.assertIn("基线：docs/new-page.md", proc.stdout)


if __name__ == "__main__":
    unittest.main()
