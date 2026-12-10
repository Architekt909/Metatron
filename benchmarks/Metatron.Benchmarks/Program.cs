// Metatron.Benchmarks — entrypoint (roadmap #8). A BenchmarkDotNet switcher over every benchmark class in
// this assembly, so a category/filter can be selected on the command line and the harness can be driven by
// scripts/bench.ps1 / scripts/bench.sh:
//
//   dotnet run -c Release --project benchmarks/Metatron.Benchmarks -- --filter "*Append*"
//   dotnet run -c Release --project benchmarks/Metatron.Benchmarks -- --filter "*"            (everything)
//   dotnet run -c Release --project benchmarks/Metatron.Benchmarks -- --list flat             (list benchmarks)
//
// Every benchmark class attaches [Config(typeof(BenchConfig))] for the shared tuned/short job + MemoryDiagnoser
// (see BenchSupport.cs). Release config is mandatory — BenchmarkDotNet refuses to run a Debug build, which is
// the right guardrail (Debug numbers are meaningless).

using BenchmarkDotNet.Running;
using Metatron.Benchmarks;

// BenchmarkSwitcher discovers every [*Benchmarks] type in this assembly and applies the args (--filter,
// --list, --join, etc.). Returning its summaries' exit code lets a non-zero BDN failure propagate to the
// shell so scripts/bench.* are gate-friendly.
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);

// A reference so the assembly-scoped switcher above has a concrete anchor type from this namespace.
namespace Metatron.Benchmarks
{
    /// <summary>Anchor type for <see cref="System.Reflection.Assembly"/> discovery; holds no behavior.</summary>
    internal sealed class Program;
}
