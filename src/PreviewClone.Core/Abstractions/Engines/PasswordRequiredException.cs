namespace PreviewClone.Core.Abstractions.Engines;

/// <summary>Thrown when a document is encrypted and no password, or a wrong one, was supplied.</summary>
public sealed class PasswordRequiredException : Exception
{
    /// <summary>Initializes a new instance with a default message.</summary>
    public PasswordRequiredException()
        : this(null, false)
    {
    }

    /// <summary>Initializes a new instance with a message.</summary>
    /// <param name="message">The message.</param>
    public PasswordRequiredException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance with a message and an inner exception.</summary>
    /// <param name="message">The message.</param>
    /// <param name="innerException">The inner exception.</param>
    public PasswordRequiredException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance for a file.</summary>
    /// <param name="filePath">The encrypted file, if known.</param>
    /// <param name="wasPasswordIncorrect">Whether a password was supplied but rejected.</param>
    public PasswordRequiredException(string? filePath, bool wasPasswordIncorrect)
        : base(wasPasswordIncorrect ? "The password is incorrect." : "The document is protected by a password.")
    {
        FilePath = filePath;
        WasPasswordIncorrect = wasPasswordIncorrect;
    }

    /// <summary>Gets the encrypted file, if known.</summary>
    public string? FilePath { get; }

    /// <summary>Gets a value indicating whether a password was supplied but rejected.</summary>
    public bool WasPasswordIncorrect { get; }
}
