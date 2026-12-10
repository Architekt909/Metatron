using System.Buffers;
using System.Text;

namespace Metatron.Tool;

// Decides whether the first bytes of a file that SQLite refused are text, which no database is. The inspector cannot
// tell an encrypted database from other binary data without the key: an encrypted SQLite3MultipleCiphers database
// starts with a random salt and continues in ciphertext. But random bytes are almost never text. A random byte is a
// character this rule accepts (printable ASCII, or tab, line feed, vertical tab, form feed, carriage return, escape)
// with a probability of about 101/256, and multi-byte UTF-8 adds little to that, so the smallest sample the rule sees
// (100 bytes, the SQLite header; a shorter file is refused before this) passes by chance with a probability below
// 10^-30. The rule is strict UTF-8 with no NUL and no other control character; escape stays in because terminal colour
// codes in a saved log use it. A file in another encoding (UTF-16, a legacy code page) is not recognized, and keeps
// the "looks encrypted" reading, which is the honest answer for bytes the rule cannot read.
internal static class TextFileSniffer
{
    private const int Escape = 0x1B;

    // Whether the sample reads as text. isWholeFile says the sample ends where the file ends: a multi-byte character cut
    // by the end of the sample is text continuing past it, while one cut by the end of the file is invalid UTF-8.
    public static bool LooksLikeText(ReadOnlySpan<byte> sample, bool isWholeFile)
    {
        if (sample.IsEmpty)
            return false;

        while (!sample.IsEmpty)
        {
            var status = Rune.DecodeFromUtf8(sample, out var rune, out var consumed);
            if (status == OperationStatus.NeedMoreData)
                return !isWholeFile;
            if (status != OperationStatus.Done || !IsTextCharacter(rune))
                return false;
            sample = sample[consumed..];
        }

        return true;
    }

    // Rune.IsControl covers C0 (U+0000 to U+001F, NUL included), DEL and C1 (U+007F to U+009F).
    private static bool IsTextCharacter(Rune rune) =>
        !Rune.IsControl(rune) || rune.Value is '\t' or '\n' or '\v' or '\f' or '\r' or Escape;
}
