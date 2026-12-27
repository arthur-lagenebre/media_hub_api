using MediaHub.Contract;

namespace MediaHub.Playlists;

public sealed record PlaylistList(IReadOnlyList<PlaylistView> Playlists);

public sealed record PlaylistCreation(string Name, [MayBeAbsent] IReadOnlyList<string>? Entries);

public sealed record TracksAddition(IReadOnlyList<string> Entries);

/// <summary>La position dans la liste affichée, donc sans les pistes disparues.</summary>
public sealed record TrackRemoval(int Index);

public sealed record TrackMove(int From, int To);
