# KcpBenchmark

基于 [BenchmarkDotNet](https://benchmarkdotnet.org/) 的 KCP 基准测试套件，用于量化评估不同内存管理策略、缓冲池回调及收发 API 的吞吐耗时与 GC 分配（`[MemoryDiagnoser]`）。

## 基准测试分组

| 测试类 | 说明 | 参数 |
| --- | --- | --- |
| `SegmentManagerBenchmarks` | 对比 `SimpleSegManager`、`PoolSegManager`、`UnSafeSegManager` 的 `Alloc` → `Encode` → `Free` 开销，以及 `ReadHeader` 协议头解析 | `64` / `512` / `1376` B |
| `KcpRoundTripBenchmarks` | 对比 3 种 `SegmentManager` 与默认缓冲 / `MemoryPool` / 零分配 `ArrayPool`（`IRentable`）在完整双端往返（含 ACK 闭环）下的耗时与分配 | `64` / `512` / `4096` B |
| `KcpRecvApiBenchmarks` | 对比 `Recv(Span)`、`Recv(IBufferWriter)`、`TryRecv()`、`TryRecv(IBufferWriter)` 与 `KcpIO.RecvAsync` 的接收路径差异 | `512` B |
| `KcpThroughputBenchmarks` | 评估单窗口 64KB 突发传输（64 条 1KB 消息）下 3 种 `SegmentManager` 的批量吞吐与分配 | `64 × 1024` B |
| `Server10kBenchmarks` | 10,000 并发连接服务端基线（响应 Issue #40）：模拟 `conv` 路由分发，对比空闲 10ms 轮询、10%/100% 活跃 64B Echo 闭环、单线程与分片并行，以及 `Pool + MemoryPool` 与默认配置 | `10,000` 连接 × `64` B |

> 所有基准均使用确定性虚拟时钟（每次回环步进 10ms，匹配 `NoDelay(1, 10, 2, 1)`），并在每次迭代完成 ACK 闭环及 `using` 释放缓冲区，避免队列堆积或非托管内存泄漏影响测量结果。

## 本地运行

必须使用 **`Release`** 配置运行（BenchmarkDotNet 会拒绝 `Debug` 构建）：

```bash
# 运行全部基准测试（耗时较长，默认导出 GitHub Markdown 报告）
dotnet run -c Release --project KcpBenchmark/KcpBenchmark.csproj -- --filter '*'

# 按类名过滤
dotnet run -c Release --project KcpBenchmark/KcpBenchmark.csproj -- --filter '*KcpRoundTripBenchmarks*'

# 10,000 并发连接服务端基准（响应 Issue #40）
dotnet run -c Release --project KcpBenchmark/KcpBenchmark.csproj -- --filter '*Server10kBenchmarks*' --job short

# 快速对比模式（适合日常调优）
dotnet run -c Release --project KcpBenchmark/KcpBenchmark.csproj -- --filter '*KcpRoundTripBenchmarks*' --job short

# 极速冒烟验证（验证所有用例可正常运行无异常）
dotnet run -c Release --project KcpBenchmark/KcpBenchmark.csproj -- --filter '*' --job dry
```

报告默认输出至 `BenchmarkDotNet.Artifacts/results/`（已在 `.gitignore` 中忽略）。

## 在 GitHub Actions 运行

进入仓库 **Actions** 页面 → 选择 **Benchmark** 工作流 → 点击 **Run workflow**，可按需填写：
- `filter`：基准过滤通配符（默认 `*`）
- `job`：运行档位（默认 `short`，可选 `default`）

运行结束后，结果表格会自动展示在运行页面的 **Summary** 中，并作为 Artifact（保留 14 天）提供下载。
