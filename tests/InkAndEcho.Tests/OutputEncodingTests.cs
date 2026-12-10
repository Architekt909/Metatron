using System.Diagnostics;
using System.Text;
using InkAndEcho.Composition;
using InkAndEcho.Engine;
using MetatronGameKit.Composition;

namespace InkAndEcho.Tests;

/*
  REGRESSION: `--force-color` through a pipe emitted MOJIBAKE, not UTF-8.

  The HUD panel border is drawn with Unicode box-drawing characters whenever colour is on. Without
  Console.OutputEncoding set, a REDIRECTED stdout on Windows uses the OEM code page (CP437) and flattens
  the six box glyphs into the single bytes 0xDA 0xC4 0xBF 0xB3 0xC0 0xD9, so the capture does not decode as
  UTF-8 at all — and `play --force-color | less -R`, the very use case the flag exists for, renders as garbage
  in any modern terminal.

  Only --force-color reaches it: without it a redirected run turns colour off and falls back to the ASCII
  border (+ - |), which encodes identically in every code page.

  WHY THIS TIER. The defect lives in the PROCESS's console write path, not in the renderer, so no in-process
  test can see it — InkAndEchoCli.Run writes to the test host's console, which has its own encoding. The only
  honest reproduction spawns the real executable with a genuinely redirected stdout and reads the RAW BYTES.
  Reading through a StreamReader would defeat the test by decoding the problem away.

  Both directions are asserted, because a fix that simply stopped emitting box characters would also make the
  first assertion pass while quietly removing the feature.

  WHICH VERB THE CHILD RUNS: `inspect` on a book recorded in-process, not a watched `play --auto`. The defect is the
  process's stdout encoding, which Program.cs pins before any verb runs, and `inspect` writes the same PageRenderer
  frame - the SidePanel border included. A watched `play` would add nothing but
  its real sleeps: a beat line waits 950 ms under --auto, and with colour every new floor blinks for five seconds.
  The book is recorded on the machine's own keystore because the child finds its keys the way every verb does.
*/
public sealed class OutputEncodingTests
{
    // Every child wait is bounded. An unbounded WaitForExit here is how a suite hangs forever on a machine
    // that is not this one — a lesson this repo has already paid for once.
    private static readonly TimeSpan ChildTimeout = TimeSpan.FromMinutes(2);

    private const char BoxVertical = '│';
    private const char BoxHorizontal = '─';
    private const char BoxTopLeft = '┌';

    // Built from the code point rather than written as an escape: an ESC typed literally into source is an
    // invisible control byte in the file, and tooling has been observed to eat the escape on the way in.
    private static readonly string AnsiIntroducer = ((char)0x1B) + "[";

    [Fact]
    [Trait("Category", "Release")] // 10 s on the Mac, suite of 2026-11-09
    public async Task Forced_colour_through_a_pipe_is_valid_utf8_box_drawing_not_code_page_bytes()
    {
        using var temp = new TempDir();
        var bytes = await RunCapturingRawBytesAsync(RecordBook(temp), forceColor: true);

        bytes.Should().NotBeEmpty("the inspected page must actually render something to encode");

        // A preamble at the head of a redirected stream is itself corruption to whatever reads it.
        bytes.Take(3).Should().NotEqual([(byte)0xEF, (byte)0xBB, (byte)0xBF], "a redirected stream must carry no BOM");

        // The assertion that would have caught the bug: strict decoding THROWS on CP437 box bytes.
        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            .GetString(bytes);

        // And the feature is still there — a fix that just dropped the box characters must not pass.
        text.Should().Contain(BoxVertical.ToString(), "the coloured panel border is drawn with box-drawing characters");
        text.Should().Contain(BoxHorizontal.ToString());
        text.Should().Contain(BoxTopLeft.ToString());
        text.Should().Contain(AnsiIntroducer, "--force-color must still emit SGR colour through the pipe");
    }

    [Fact]
    [Trait("Category", "Release")] // 18 s on the Mac, suite of 2026-11-09
    public async Task A_plain_piped_run_is_valid_utf8_and_uses_the_ascii_border()
    {
        using var temp = new TempDir();
        var bytes = await RunCapturingRawBytesAsync(RecordBook(temp), forceColor: false);

        bytes.Should().NotBeEmpty();

        var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
            .GetString(bytes);

        // The border falls back to ASCII when colour is off — that is the whole reason the bug was
        // unreachable before --force-color existed.
        text.Should().NotContain(BoxVertical.ToString(), "a plain run draws its border with ASCII");
        text.Should().NotContain(BoxHorizontal.ToString());
        text.Should().NotContain(BoxTopLeft.ToString());
        text.Should().NotContain(AnsiIntroducer, "a redirected run without the flag emits no colour");

    }

    // A finished seed-3 campaign (it descends and shreds, so the page carries every kind of tile), written through the
    // engine onto a store keyed by the machine's own keystore - silently, since the banner is not under test here.
    private static string RecordBook(TempDir temp)
    {
        var db = temp.PathTo("book.db");
        var keys = KeystoreSelector.Select(db, TextWriter.Null);
        using var store = StoreComposition.Open(db, keys.Provider, DeterministicProfile.NewClock(), DeterministicProfile.NewIds());
        TestCampaign.StartOn(store, seed: 3, name: GameRules.DefaultScribeName).PlayToTheEnd().Should().BeTrue();
        return db;
    }

    // Spawns the real executable with a genuinely redirected stdout and returns the bytes verbatim — no
    // StreamReader, because decoding is exactly what must not happen before the assertion.
    private static async Task<byte[]> RunCapturingRawBytesAsync(string db, bool forceColor)
    {
        // The muxer + the managed dll, rather than the apphost: `InkAndEcho.exe` only exists on Windows.
        var dll = Path.Combine(AppContext.BaseDirectory, "InkAndEcho.dll");
        File.Exists(dll).Should().BeTrue("the sample is a project reference, so its assembly sits beside the tests");

        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(dll);
        psi.ArgumentList.Add("inspect");
        psi.ArgumentList.Add(db);
        if (forceColor)
            psi.ArgumentList.Add("--force-color");

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("could not start the sample process");

        process.StandardInput.Close(); // inspect reads no keys; an open stdin would just hold the pipe open

        using var buffer = new MemoryStream();
        using var cts = new CancellationTokenSource(ChildTimeout);
        await process.StandardOutput.BaseStream.CopyToAsync(buffer, cts.Token).ConfigureAwait(false);
        await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);

        process.ExitCode.Should().Be(0, "inspecting an intact book must complete cleanly");
        return buffer.ToArray();
    }
}
