#!/usr/bin/env python3
r"""
執行 ImsApp.Core 單元測試並產出 Markdown 報告。

    python run_tests.py                    # 執行並產生 ..\TestReport.md
    python run_tests.py --out report.md    # 指定輸出檔
    python run_tests.py --no-run           # 不重跑，只把既有的 .trx 轉成報告

原理：以 dotnet test 的 trx logger 產生 XML 結果，再轉成人看得懂的表格。
"""
import argparse
import glob
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from datetime import datetime

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
TESTPROJ = os.path.join(ROOT, "ImsApp.Core.Tests")
TRXDIR = os.path.join(TESTPROJ, "TestResults")


def run_tests():
    os.makedirs(TRXDIR, exist_ok=True)
    for old in glob.glob(os.path.join(TRXDIR, "*.trx")):
        try:
            os.remove(old)
        except OSError:
            pass

    cmd = ["dotnet", "test", TESTPROJ,
           "--logger", "trx;LogFileName=results.trx",
           "--results-directory", TRXDIR]
    print("› " + " ".join(cmd))
    proc = subprocess.run(cmd, cwd=ROOT)
    return proc.returncode


def latest_trx():
    files = glob.glob(os.path.join(TRXDIR, "*.trx"))
    return max(files, key=os.path.getmtime) if files else None


def pretty(name):
    """xUnit 的完整方法名 -> 可讀敘述

    注意：參數化測試的引數可能含點號（例如 sip:100@example.org），
    因此只能就「括號前」的部分去掉命名空間，不可對整串 split(".")。
    """
    paren = name.find("(")
    head = name if paren < 0 else name[:paren]
    params = "" if paren < 0 else name[paren:]
    base = head.split(".")[-1]
    return base.replace("_", " ") + (" " + params if params else "")


def parse(path):
    root = ET.parse(path).getroot()

    # unitTestId -> 類別名稱
    cls = {}
    for d in root.findall(".//t:TestDefinitions/t:UnitTest", NS):
        tm = d.find("t:TestMethod", NS)
        if tm is not None:
            cls[d.get("id")] = tm.get("className", "").split(".")[-1]

    results = []
    for r in root.findall(".//t:Results/t:UnitTestResult", NS):
        msg = r.find(".//t:Message", NS)
        trace = r.find(".//t:StackTrace", NS)
        results.append({
            "cls": cls.get(r.get("testId"), "?"),
            "name": r.get("testName", ""),
            "outcome": r.get("outcome", ""),
            "duration": r.get("duration", ""),
            "message": (msg.text or "").strip() if msg is not None else "",
            "trace": (trace.text or "").strip() if trace is not None else "",
        })

    counters = root.find(".//t:ResultSummary/t:Counters", NS)
    summary = dict(counters.attrib) if counters is not None else {}
    times = root.find(".//t:Times", NS)
    return results, summary, (times.attrib if times is not None else {})


def dur(s):
    """00:00:00.1234567 -> 123 ms"""
    m = re.match(r"(\d+):(\d+):([\d.]+)", s or "")
    if not m:
        return "-"
    total = int(m.group(1)) * 3600 + int(m.group(2)) * 60 + float(m.group(3))
    return f"{total*1000:.0f} ms" if total < 1 else f"{total:.2f} s"


def write_report(results, summary, times, out):
    total = int(summary.get("total", len(results)))
    passed = int(summary.get("passed", 0))
    failed = int(summary.get("failed", 0))
    skipped = total - passed - failed

    by_cls = {}
    for r in results:
        by_cls.setdefault(r["cls"], []).append(r)

    L = []
    L.append("# ImsApp.Core 單元測試報告\n")
    L.append(f"產生時間：{datetime.now():%Y-%m-%d %H:%M:%S}\n")

    verdict = "✅ 全部通過" if failed == 0 else f"❌ {failed} 項失敗"
    L.append(f"## 總覽\n")
    L.append(f"**{verdict}**\n")
    L.append("| 項目 | 數量 |")
    L.append("|---|---:|")
    L.append(f"| 總計 | {total} |")
    L.append(f"| 通過 | {passed} |")
    L.append(f"| 失敗 | {failed} |")
    if skipped:
        L.append(f"| 略過 | {skipped} |")
    L.append("")

    for cls in sorted(by_cls):
        items = by_cls[cls]
        nfail = sum(1 for i in items if i["outcome"] != "Passed")
        mark = "✅" if nfail == 0 else "❌"
        L.append(f"## {mark} {cls}　({len(items) - nfail}/{len(items)})\n")
        L.append("| 結果 | 測試 | 耗時 |")
        L.append("|:--:|---|---:|")
        for i in sorted(items, key=lambda x: x["name"]):
            ok = "✅" if i["outcome"] == "Passed" else "❌"
            L.append(f"| {ok} | {pretty(i['name'])} | {dur(i['duration'])} |")
        L.append("")

        for i in items:
            if i["outcome"] != "Passed":
                L.append(f"<details><summary>❌ {pretty(i['name'])} — 失敗詳情</summary>\n")
                L.append("```")
                L.append(i["message"] or "(無訊息)")
                if i["trace"]:
                    L.append("")
                    L.append(i["trace"])
                L.append("```")
                L.append("\n</details>\n")

    L.append("---\n")
    L.append("## 涵蓋範圍\n")
    L.append("| 受測元件 | 說明 |")
    L.append("|---|---|")
    L.append("| `JsonConfigurationService` | 設定讀寫、型別轉換、持久化、損毀檔韌性、變更事件 |")
    L.append("| `UriUtils` | SIP URI 正規化、使用者名稱擷取、電話號碼處理 |")
    L.append("")
    L.append("> 註：`UriUtils` 部分方法內部使用 doubango 的 `SipUri`，會載入 x86 原生 DLL，")
    L.append("> 因此測試專案必須為 `PlatformTarget=x86`。\n")
    L.append("本報告由 `tools/run_tests.py` 自動產生。\n")

    with open(out, "w", encoding="utf-8", newline="\n") as f:
        f.write("\n".join(L))
    return failed


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default=os.path.join(ROOT, "TestReport.md"))
    ap.add_argument("--no-run", action="store_true", help="不重跑，只轉換既有 .trx")
    a = ap.parse_args()

    if not a.no_run:
        run_tests()

    trx = latest_trx()
    if not trx:
        sys.exit(f"找不到測試結果 (.trx)，預期位置：{TRXDIR}")

    results, summary, times = parse(trx)
    failed = write_report(results, summary, times, a.out)

    print(f"\n報告已產生：{os.path.abspath(a.out)}")
    print(f"  總計 {summary.get('total','?')}　通過 {summary.get('passed','?')}　失敗 {summary.get('failed','?')}")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
