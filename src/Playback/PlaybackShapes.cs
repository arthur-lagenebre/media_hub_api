using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using MediaHub.Accounts;
using MediaHub.Catalog;
using MediaHub.Contract;

namespace MediaHub.Playback;

/// <summary>Ce que le lecteur sait lire et ce qu'il veut.</summary>
public sealed record PlayOrder([MayBeAbsent] PlayerAbilities? Caps, [Description("La piste audio voulue ; null : celle que choisissent les langues du compte.")] int? Audio = null, [Description("Débit maximal ; 0 : aucun.")] long MaxKbps = 0, [Description("Hauteur maximale ; 0 : aucune.")] long MaxHeight = 0, [MayBeAbsent, AllowedValues("pc", "phone", "tablet", "tv")] string? Device = null);

/// <summary>Des noms de codecs à la façon de ffprobe (`h264`, `hevc`, `hevc10`, `aac`…), pas des types MIME.</summary>
public sealed record PlayerAbilities([MayBeAbsent] IReadOnlyList<string>? Video, [MayBeAbsent] IReadOnlyList<string>? Audio, [MayBeAbsent] IReadOnlyList<string>? Containers, [MayBeAbsent] long? Channels, [MayBeAbsent] long? Height, [MayBeAbsent] bool? Hdr);

public sealed record PlayPlan(string Entry, string Item, string Title, string Show, long? Season, double? Number, [AllowedValues("direct", "remux", "transcode")] string Mode, [Description("Pourquoi le fichier ne se lit pas tel quel.")] IReadOnlyList<string> Why, [Description("L'adresse à lire, relative.")] string Url, bool Seekable, double Duration, double Resume, string Warning, IReadOnlyList<PlanAudio> Audio, IReadOnlyList<PlanSub> Subs, PlanVideo? Video, PlanNext? Next, IReadOnlyList<PlanChapter> Chapters, [MayBeAbsent] ProgressView? Progress);

public sealed record PlanAudio(int Index, string Label, string Lang, bool Selected, bool Commentary);

/// <summary>`Url` est vide pour une piste que le serveur ne sait pas rendre.</summary>
public sealed record PlanSub(string Id, string Label, string Lang, bool Forced, bool Default, bool Text, [AllowedValues("pgs", "")] string Image, [AllowedValues("mkv", "fichier")] string Where, string Url, bool Selected);

public sealed record PlanVideo(string Codec, long Width, long Height, bool Hdr);

/// <summary>`Saga` : le film suivant d'une saga, à proposer sans le lancer tout seul.</summary>
public sealed record PlanNext(string Id, string Title, long? Season, double? Number, [MayBeAbsent] ProgressView? Progress, [MayBeAbsent] string? Saga);

public sealed record PlanChapter(string Title, double Start, double End, [AllowedValues("intro", "credits")] string? Skip);

/// <summary>L'image clé d'où part vraiment le flux, en secondes.</summary>
public sealed record StreamStart(double Start);

public sealed record VlcLink(string Url, string Title, double Resume);

/// <summary>`Position` et `Duration` : des secondes, ou des pages pour un livre.</summary>
public sealed record ProgressReport(string Entry, double Position = 0, double Duration = 0, bool Done = false);

public sealed record ProgressAnswer(bool Ok, bool Done);

public sealed record DownloadList(IReadOnlyDictionary<string, DownloadState> Downloads);

public sealed record DownloadState([AllowedValues("running", "done", "stopped", "unknown")] string State, [MayBeAbsent] long? Bytes, [MayBeAbsent] long? Size);

/// <summary>Ce que le serveur et le compte permettent. `RequestsPending` et `SuggestionsNew` : pour l'administrateur seulement ; `Token` : un jeton de session neuf, à garder à la place d'un ancien.</summary>
public sealed record StateView(string Version, IReadOnlyList<LibraryState> Libraries, bool Ffmpeg, bool Ffprobe, bool Tmdb, bool Discord, bool Auth, AccountView User, AccountSettings Settings, int Api, bool Busy, int Streams, int MaxStreams, bool CanRequest, bool RequestSearch, [MayBeAbsent] long? RequestsPending, [MayBeAbsent] long? SuggestionsNew, [MayBeAbsent] string? Token);

public sealed record LibraryState(string Id, string Label, string DefaultLabel, [AllowedValues("movies", "shows", "music", "books")] string Kind, long Count, [Description("Le dernier scan, en secondes Unix.")] double? Scanned, bool Exists, bool Play, bool Download);

public sealed record ActivityView(string Version, long Uptime, bool Busy, bool Blocking, int Streams, int MaxStreams, ActivityCounts Counts, IReadOnlyList<TransferView> Transfers, IReadOnlyList<DecisionView> Decisions);

public sealed record ActivityCounts(int Playing, int Downloads, int Uploads, int Remux, int Transcodes, int Backups);

public sealed record TransferView(string User, string Title, string Library, [AllowedValues("direct", "audio", "remux", "transcode", "download", "upload", "backup")] string Kind, [AllowedValues("local", "tailscale", "internet")] string Origin, string Agent, long Started, long Last, long Bytes, int Connections, [MayBeAbsent] string? Device);

public sealed record DecisionView(long At, string User, string Device, string Agent, string Entry, string Title, PlayerAbilities Caps, string Mode, IReadOnlyList<string> Why);

/// <summary>La dernière décision de lecture jointe à un signalement.</summary>
public sealed record DecisionContext(long At, string Mode, IReadOnlyList<string> Why, string Device, PlayerAbilities Caps);
