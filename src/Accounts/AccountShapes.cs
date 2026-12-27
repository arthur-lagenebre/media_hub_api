using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using MediaHub.Contract;

namespace MediaHub.Accounts;

public sealed record AccountList(IEnumerable<AccountListing> Users);

/// <summary>`User` : facultatif quand le serveur n'a qu'un compte.</summary>
public sealed record Credentials(string Password, [MayBeAbsent] string? User);

/// <summary>Les deux jetons d'un compte ; vides, et sans `User`, sur un serveur ouvert.</summary>
public sealed record TokenAnswer(string Token, string MediaToken, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AccountView? User);

public sealed record NewAccount(string Name, string Password, [AllowedValues("admin", "user")] string Role = "user");

public sealed record RightsChange(IReadOnlyDictionary<string, RightsPatch> Rights);

/// <summary>Un droit absent ne change pas.</summary>
public sealed record RightsPatch([MayBeAbsent] bool? View, [MayBeAbsent] bool? Play, [MayBeAbsent] bool? Download);

/// <summary>Le seul champ lu porte le nom du droit de l'adresse.</summary>
public sealed record FlagChange([MayBeAbsent] bool? Upload, [MayBeAbsent] bool? Request, [MayBeAbsent] bool? RemoteDownload, [MayBeAbsent] bool? Discord);

public sealed record NameChange(string Name);

/// <summary>`Current` : le mot de passe actuel, obligatoire pour son propre compte.</summary>
public sealed record PasswordReset(string Password, [MayBeAbsent] string? Current);

public sealed record PasswordChange(string Current, string New);

public sealed record PasswordProof(string Current);

public sealed record OwnNameChange(string Current, string Name);

/// <summary>Le nouveau jeton de session, à garder à la place de l'ancien, qui ne vaut plus.</summary>
public sealed record RenewedSession(bool Ok, string Token);

/// <summary>`Token` n'est là que si l'administrateur a changé son propre mot de passe.</summary>
public sealed record PasswordResetAnswer(bool Ok, [MayBeAbsent] string? Token);

public sealed record SettingsAnswer([Shapes(typeof(AccountSettings))] object Settings);

public sealed record AccountSettings([AllowedValues("albums", "artists")] string MusicView, [AllowedValues("sagas", "films")] string MovieView, [AllowedValues("show", "hide")] string HomeLatest, [AllowedValues("show", "hide")] string HomeUnseen, [AllowedValues("1", "2", "3")] string HomeShelfRows, [AllowedValues("6", "12", "18", "24")] string HomeUnseenCount, [AllowedValues("random", "rating", "added")] string HomeUnseenSort, [AllowedValues("show", "hide")] string HomeRequests, [AllowedValues("show", "hide")] string HomeRecommend, [AllowedValues("show", "image", "image_summary", "all")] string HideSpoilers, [AllowedValues("never", "forced", "foreign", "always")] string SubMode, IReadOnlyList<string> AudioLangs, IReadOnlyList<string> SubLangs);

/// <summary>Un réglage absent ne change pas ; une liste se remplace en entier.</summary>
public sealed record SettingsChange([MayBeAbsent, AllowedValues("albums", "artists")] string? MusicView, [MayBeAbsent, AllowedValues("sagas", "films")] string? MovieView, [MayBeAbsent, AllowedValues("show", "hide")] string? HomeLatest, [MayBeAbsent, AllowedValues("show", "hide")] string? HomeUnseen, [MayBeAbsent, AllowedValues("1", "2", "3")] string? HomeShelfRows, [MayBeAbsent, AllowedValues("6", "12", "18", "24")] string? HomeUnseenCount, [MayBeAbsent, AllowedValues("random", "rating", "added")] string? HomeUnseenSort, [MayBeAbsent, AllowedValues("show", "hide")] string? HomeRequests, [MayBeAbsent, AllowedValues("show", "hide")] string? HomeRecommend, [MayBeAbsent, AllowedValues("show", "image", "image_summary", "all")] string? HideSpoilers, [MayBeAbsent, AllowedValues("never", "forced", "foreign", "always")] string? SubMode, [MayBeAbsent] IReadOnlyList<string>? AudioLangs, [MayBeAbsent] IReadOnlyList<string>? SubLangs);
