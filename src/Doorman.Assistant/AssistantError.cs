namespace Doorman.Assistant;

/// <summary>Why the assistant did not answer. Translated in the UI by enum name.</summary>
public enum AssistantError
{
    // Refused by Doorman: nothing was sent.
    Disabled,
    VaultLocked,
    ConnectionNotFound,
    ConnectionNotAllowed,
    DailyLimitReached,
    ModelMissing,
    InvalidAddress,
    KeyMissing,

    /// <summary>The saved key was typed for another provider or address.</summary>
    KeyForAnotherAddress,

    /// <summary>A setting or the connection changed after the text was prepared: prepare it again.</summary>
    Changed,

    // Answered by the provider, or no answer at all.
    TooLarge,
    InvalidKey,
    NoCredit,
    RateLimited,
    ModelNotFound,

    /// <summary>The provider did not accept the request (usually a parameter the model does not know).</summary>
    RequestRejected,

    /// <summary>The model declined to answer.</summary>
    Refused,
    Overloaded,
    ServerError,

    /// <summary>The answer is not in the format of the chosen provider.</summary>
    InvalidResponse,

    /// <summary>The connection fell in the middle of the answer.</summary>
    Interrupted,
    Offline,
    Timeout,
}

/// <summary>
/// The assistant refused or failed. Carries only the reason: provider messages can quote the key or the content, so
/// they are read to find the reason and then dropped.
/// </summary>
public sealed class AssistantException(AssistantError error) : Exception($"The assistant did not answer: {error}.")
{
    public AssistantError Error { get; } = error;
}
