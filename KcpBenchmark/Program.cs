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
            // BenchmarkDotNet 默认配置已内置 GitHub Markdown 导出器，无需重复添加
            BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
        }
    }
}
