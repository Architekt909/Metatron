#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// Runs the BenchmarkDotNet harness in benchmarks/Metatron.Benchmarks. It is a development tool: the project is never
// packaged and is not part of any check. Every argument goes to BenchmarkDotNet exactly as typed, short options such
// as -d, -v, -a, -e and -i included, and --help is answered by BenchmarkDotNet. Examples:
//   bench                          every benchmark (the at-scale tier is slow)
//   bench --filter '*Append*'      one category
//   bench --list flat              list the benchmarks without running them
// The build is always Release: BenchmarkDotNet refuses a Debug build, whose numbers would mean nothing.
const string Usage = "usage: bench [BenchmarkDotNet arguments]";

return await Job.RunAsync("bench", Usage, [], async () =>
{
    var project = Repo.PathTo("benchmarks", "Metatron.Benchmarks", "Metatron.Benchmarks.csproj");
    return await Command.Of("dotnet", "run", "-c", "Release", "--project", project, "--").With(args).RunAsync();
});
