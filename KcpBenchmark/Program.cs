using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Running;

namespace KcpBenchmark
{
    /// <summary>
    /// BenchmarkDotNet 启动入口。
    /// 支持通过命令行参数传入 --filter、--job、--exporters 等选项。
    /// </summary>
    public static class Program
    {
        public static void Main(string[] args)
        {
            // 默认输出 GitHub Markdown 报告，便于直接贴入 README 或 Actions Summary
            var config = DefaultConfig.Instance.AddExporter(MarkdownExporter.GitHub);
            BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
        }
    }
}
