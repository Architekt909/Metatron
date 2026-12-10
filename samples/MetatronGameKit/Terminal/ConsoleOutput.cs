using System.Security;
using System.Text;

namespace MetatronGameKit.Terminal;

/*
  ConsoleOutput — the console setting a game makes before it writes a single character: UTF-8 output.

  SidePanel draws its border with Unicode box-drawing characters whenever color is on. On Windows a redirected
  stdout is encoded with the OEM code page (CP437), which flattens those six glyphs into the single bytes
  0xDA 0xC4 0xBF 0xB3 0xC0 0xD9 - mojibake in any UTF-8 reader. A game run with --force-color through a pipe
  (`| less -R`) takes exactly that path, and so do the frame captures an automated player reads. (Without
  --force-color a redirected run turns color off and draws the ASCII border, which encodes identically in every
  code page.) UTF-8 output also keeps prose's em dash from being best-fit-mapped down to a hyphen.

  BOM-free on purpose: a preamble at the head of a redirected stream is itself corruption to the tools that read
  it. Guarded because the docs list IOException and SecurityException for this setter, and an encoding the game
  could not set is a cosmetic problem - never a reason to fail to start.
*/
internal static class ConsoleOutput
{
    // Call once, first thing in Main, before any output.
    internal static void PinUtf8()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch (IOException)
        {
            // No console attached, or the host refused the change. Fall through and run.
        }
        catch (SecurityException)
        {
            // Locked-down host. Same story: run, and accept the borders the platform gives.
        }
    }
}
