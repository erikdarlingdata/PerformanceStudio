namespace PlanViewer.Core.Interfaces;

/// <summary>
/// The credential store could not be read, so nobody knows whether it holds the login. The message
/// is for the user.
/// </summary>
public sealed class CredentialReadException(string message, Exception innerException)
    : Exception(message, innerException);
