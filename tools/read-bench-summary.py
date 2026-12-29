"""汇总 read-bench 或 read-bench-lab 的完整 JSONL，拒绝缺轮或重复的记录。"""
import json
from pathlib import Path
from statistics import median
import sys


def summarize(path):
    groups = {}
    for line in path.read_text(encoding="utf-8-sig").splitlines():
        row = json.loads(line)
        group = groups.setdefault((row["workload"], row["mode"]), {})
        number = row["round"]
        if number in group:
            raise ValueError(f"{path} 有重复记录 {row['workload']} {row['mode']} {number}")
        group[number] = row
    ram = ("photo-64k", "video-1m", "seek-64k", "seek-4k", "repeat-4k", "dual-4k")
    lab = ("seq-1m", "seq-64k", "seq-4k", "seek-4k", "repeat-4k", "dual-4k")
    if any(mode == "Catalog" for _, mode in groups):
        workloads = {case: ("Catalog", "Staged", "Callback") for case in ram}
    else:
        workloads = {case: ("ImageSource", "LabIPC") for case in lab}
        workloads.update({case: ("OneRun", "SixteenRuns") for case in ("runs-64k", "runs-1m")})
    if set(groups) != {(case, mode) for case, modes in workloads.items() for mode in modes}:
        raise ValueError(f"{path} 的测试组合不完整")
    columns = ("targetBytes", "requestBytes", "workers", "calls", "warmPerWorker")
    for case, modes in workloads.items():
        sizes = {tuple(row[field] for field in columns) for mode in modes for row in groups[case, mode].values()}
        if len(sizes) != 1 or any(set(groups[case, mode]) != set(range(6)) for mode in modes):
            raise ValueError(f"{path} 的 {case} 缺轮或各组参数不一致")
    print(path)
    print("六轮中位数。首读指新工作线程首次调用，未清除系统缓存。")
    print("吞吐含逐块校验。CPU 为六轮当前进程毫秒总和，分配仅计工作线程，每次请求按字节计。")
    print("末列为逐轮 p50 与同轮该场景首组的比值。")
    print("workload    mode          MiB/s   first_us   p50_us   p95_us   p99_us   CPU_ms   B/req    I/O   p50/base")
    for case, modes in workloads.items():
        baseline = groups[case, modes[0]]
        for mode in modes:
            trials = groups[case, mode]
            samples = list(trials.values())
            first = median(t for r in samples for t in r["firstWorkerUs"])
            throughput, p50, p95, p99 = (median(r[k] for r in samples)
                                         for k in ("checkedMiBs", "p50us", "p95us", "p99us"))
            cpu = sum(r["processCpuMs"] for r in samples)
            allocated = sum(r["workerBytes"] for r in samples) / sum(r["calls"] for r in samples)
            io = {r["sourceCallsPerRequest"] for r in samples}
            calls = "-" if io == {None} else ",".join(f"{v:g}" for v in sorted(io))
            ratios = [trials[i]["p50us"] / baseline[i]["p50us"] if baseline[i]["p50us"] else None
                      for i in range(6)]
            paired = " ".join("-" if x is None else f"{x:.2f}" for x in ratios)
            print(f"{case:11} {mode:11} {throughput:9.1f} {first:10.1f} {p50:8.1f} {p95:8.1f} "
                  f"{p99:8.1f} {cpu:8.1f} {allocated:7.1f} {calls:>6}   {paired}")


if __name__ == "__main__":
    if len(sys.argv) < 2:
        raise SystemExit("用法为 python tools/read-bench-summary.py 结果.jsonl [另一份结果.jsonl]")
    for name in sys.argv[1:]:
        summarize(Path(name))
