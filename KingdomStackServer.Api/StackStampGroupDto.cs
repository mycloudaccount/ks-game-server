namespace KingdomStackServer.Api;

public sealed record StackStampGroupDto(
    string StackId,
    string Name,
    string AnchorEntryId,
    string[] EntryIds,
    // Old stamps may still carry these two links. They are kept only so old stamps read back as they were
    // saved (Studio flattens them). New stamps must leave them empty: stacks inside stacks are not supported (#119).
    string[]? ChildStackIds = null,
    string? ParentStackId = null);
