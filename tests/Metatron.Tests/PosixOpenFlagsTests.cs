using System.Runtime.InteropServices;
using Metatron.Sqlite;

namespace Metatron.Tests;

/// <summary>
/// <see cref="Posix.OpenFlags.For"/> against the open(2) flag values the OS headers define: xnu bsd/sys/fcntl.h for
/// Darwin; for Linux, include/uapi/asm-generic/fcntl.h and the arch/*/include/uapi/asm/fcntl.h headers that override it.
/// </summary>
public sealed class PosixOpenFlagsTests
{
    [Theory]
    [InlineData("macos", Architecture.Arm64, 0x200, 0x100000, 0x1000000)]
    [InlineData("macos", Architecture.X64, 0x200, 0x100000, 0x1000000)]
    [InlineData("maccatalyst", Architecture.Arm64, 0x200, 0x100000, 0x1000000)]
    [InlineData("ios", Architecture.Arm64, 0x200, 0x100000, 0x1000000)]
    [InlineData("tvos", Architecture.Arm64, 0x200, 0x100000, 0x1000000)]
    [InlineData("linux", Architecture.X64, 0x40, 0x10000, 0x80000)]
    [InlineData("linux", Architecture.X86, 0x40, 0x10000, 0x80000)]
    [InlineData("linux", Architecture.S390x, 0x40, 0x10000, 0x80000)]
    [InlineData("linux", Architecture.LoongArch64, 0x40, 0x10000, 0x80000)]
    [InlineData("linux", Architecture.RiscV64, 0x40, 0x10000, 0x80000)]
    [InlineData("linux", Architecture.Arm64, 0x40, 0x4000, 0x80000)]
    [InlineData("linux", Architecture.Arm, 0x40, 0x4000, 0x80000)]
    [InlineData("linux", Architecture.Armv6, 0x40, 0x4000, 0x80000)]
    [InlineData("linux", Architecture.Ppc64le, 0x40, 0x4000, 0x80000)]
    [InlineData("android", Architecture.Arm64, 0x40, 0x4000, 0x80000)]
    [InlineData("android", Architecture.X64, 0x40, 0x10000, 0x80000)]
    public void Open_flags_are_the_header_values_of_the_os_and_architecture(
        string os, Architecture architecture, int create, int directory, int closeOnExec) =>
        Posix.OpenFlags.For(os, architecture).Should().BeEquivalentTo(new Posix.OpenFlags(create, directory, closeOnExec));

    [Theory]
    [InlineData("freebsd", Architecture.X64)]
    [InlineData("browser", Architecture.Wasm)]
    [InlineData("linux", Architecture.Wasm)]
    public void An_os_or_architecture_without_values_is_refused_by_name(string os, Architecture architecture)
    {
        var act = () => Posix.OpenFlags.For(os, architecture);

        act.Should().Throw<PlatformNotSupportedException>().WithMessage($"*{os}*");
    }
}
