using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;
using MediaHub.Contract;

namespace MediaHub.Jobs;

public sealed record JobView(long Id, string Label, [AllowedValues("waiting", "running", "done", "failed")] string Status, long Queued, long? Started, long? Ended, [Description("Le bilan de la tâche ; sa forme dépend d'elle et n'est pas fixée.")] JsonElement? Result, [MayBeAbsent] IReadOnlyList<string>? Log);

public sealed record JobAnswer(JobView Job);

public sealed record JobList(IReadOnlyList<JobView> Jobs, bool Busy);

/// <summary>Sans `Lib`, toutes les bibliothèques.</summary>
public sealed record ScanOrder([MayBeAbsent] string? Lib);

public sealed record LibraryChoice(string Lib);

/// <summary>Sans `Apply`, compte sans rien supprimer.</summary>
public sealed record CleanupOrder(bool Apply = false);

/// <summary>Un nom vide, null ou absent rétablit celui d'origine.</summary>
public sealed record LabelChange(string? Label = null);

public sealed record LibraryNaming(string Id, string Label, string DefaultLabel, [AllowedValues("movies", "shows", "music", "books")] string Kind);

public sealed record RemovedImages(bool Ok, long Removed);

public sealed record DiscordQueued(long Queued);

public sealed record DiscordStatus(DiscordTrack? Current, bool Paused, IReadOnlyList<DiscordTrack> Queue, [property: JsonPropertyName("voiceChannelId")] string? VoiceChannelId);

public sealed record DiscordTrack(long Id, [property: JsonPropertyName("relativePath")] string RelativePath, string Title);

/// <summary>`Skipped` pour skip, `Ok` pour pause et resume, rien pour stop.</summary>
public sealed record DiscordDone([MayBeAbsent] bool? Skipped, [MayBeAbsent] bool? Ok);
