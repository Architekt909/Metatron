namespace Metatron.Scripts;

/// <summary>
/// A failure the script has already explained: <see cref="Job.RunAsync"/> prints <see cref="Exception.Message"/> on standard
/// error and exits with <see cref="ExitCode"/>, without a stack trace. Throw it for an expected failure (a step went
/// red, a tool is missing); anything else is a bug in the script and is reported as one.
/// </summary>
public sealed class ScriptFailedException : Exception
{
    /// <summary>Creates a failure that ends the script with <paramref name="exitCode"/>.</summary>
    public ScriptFailedException(string message, int exitCode)
        : base(message)
    {
        ArgumentOutOfRangeException.ThrowIfZero(exitCode);
        ExitCode = exitCode;
    }

    /// <summary>Creates a failure with the default exit code.</summary>
    public ScriptFailedException(string message)
        : this(message, ExitCodes.Failure)
    {
    }

    /// <summary>Creates a failure with a generic message and the default exit code.</summary>
    public ScriptFailedException()
        : this("the script failed")
    {
    }

    /// <summary>Creates a failure with the default exit code and a cause.</summary>
    public ScriptFailedException(string message, Exception innerException)
        : base(message, innerException) => ExitCode = ExitCodes.Failure;

    /// <summary>The process exit code; never zero.</summary>
    public int ExitCode { get; }
}

/// <summary>
/// The arguments were wrong. <see cref="Job.RunAsync"/> prints the message and the script's usage text and exits with
/// <see cref="ExitCodes.Usage"/>. Nothing has run when this is thrown.
/// </summary>
public sealed class UsageException : Exception
{
    /// <summary>Creates a usage error naming what was wrong.</summary>
    public UsageException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a usage error with a generic message.</summary>
    public UsageException()
        : this("the arguments are not valid")
    {
    }

    /// <summary>Creates a usage error with a cause.</summary>
    public UsageException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
