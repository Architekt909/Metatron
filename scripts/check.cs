#:project Metatron.Scripts/Metatron.Scripts.csproj
using Metatron.Scripts;

// The one command that checks a change before a pull request: format verify, then the build, then the full suite
// (the same code test-full runs). It stops at the first step that fails, names it, and exits with that step's code.
//
// --push-plan serves the pre-push hooks. git hands a pre-push hook the refs being pushed on standard input; a push
// that only deletes refs sends no code, so there is nothing to check. The hook asks this option first and runs the
// check (or, in the maintainer's hook, its own steps) only when the answer is "run".
const string Usage = """
    usage: check [--push-plan]
      (no option)   format verify, build, then the full suite; stops at the first failure and exits with its code
      --push-plan   read the refs a pre-push hook receives on standard input and print one word: "skip" when
                    the push only deletes refs, otherwise "run". Checks nothing.

    Any other argument is refused with exit code 2.
    """;

return await Job.RunAsync("check", Usage, args, async () =>
{
    var cli = CommandLine.Parse(args, [new OptionSpec("push-plan")]);
    if (cli.Has("push-plan"))
    {
        // A terminal is not a hook's pipe: reading it would wait for input nobody knows to type. With no refs to
        // read, running the check is the safe answer.
        var refs = Console.IsInputRedirected ? await Console.In.ReadToEndAsync() : string.Empty;
        // A bare line feed, not the platform's line ending: the hook compares the word in sh, which strips a trailing
        // line feed but would keep a carriage return, so on Windows "skip\r" would never equal "skip".
        await Console.Out.WriteAsync((PushedRefs.OnlyDeletes(refs) ? "skip" : "run") + "\n");
        return ExitCodes.Success;
    }

    var fullSuite = new GateStep(
        "full suite",
        "Fix the failing tests above.",
        () => FullSuite.RunAsync());

    var exitCode = await GateSequence.RunAsync([GateSequence.FormatVerify, GateSequence.Build, fullSuite]);
    if (exitCode == ExitCodes.Success)
    {
        await Console.Out.WriteLineAsync();
        Job.Say("PASSED - format, build and the full suite are green.");
    }

    return exitCode;
});
