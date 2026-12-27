using MediaHub.Contract;

namespace MediaHub.Inbox;

/// <summary>Le fichier rangé : le nom retenu, le dossier du compte et le sous-dossier.</summary>
public sealed record InboxReceipt(string Name, long Size, string Account, string Dir);

/// <summary>`Used` et `Extensions` ne sont là qu'avec `?mine=1`.</summary>
public sealed record InboxListing(IReadOnlyList<InboxFile> Files, [MayBeAbsent] long? Used, [MayBeAbsent] IReadOnlyList<string>? Extensions);

public sealed record InboxFile(string Account, string Dir, string Name, long Size, long Date, string User, bool Deleted);
