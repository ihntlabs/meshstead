namespace Meshstead.Channels;

/// <summary>Outcome of attempting to send one message through a messaging channel.</summary>
public enum ChannelSendOutcome
{
    Sent = 0,
    Unreachable = 1,
    TransientFailure = 2,
    PermanentFailure = 3,
}
