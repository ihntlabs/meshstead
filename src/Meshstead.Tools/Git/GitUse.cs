namespace Meshstead.Tools.Git;

/// <summary>
/// One command's credentialed Git use, as its window kept it: the provider kind and connection the credential belongs to, the
/// account login and owner/repository the request named (the audit identity, already normalized by <see cref="GitSmartRequest"/>:
/// one spelling, one optional <c>.git</c> removed; empty for an API request that names no repository), the operation, and how many
/// brokered requests carried it. An entry means the broker attempted a credentialed request - never that Git accepted a ref, a push completed, or the working tree is valid; Git's
/// own answer is the authority for those. At most <see cref="EgressRecord.MaxRows"/> unique entries per command;
/// <see cref="EgressRecord.MoreGitUses"/> counts the ones left out. Kept only inside <see cref="NetworkUse"/>, under the command
/// result's scope and tags; never a console log line, a span, or a message.
/// </summary>
public sealed record GitUse(
    string Kind, Guid ConnectionId, string Account, string Repository, GitOperation Operation, int Requests);
