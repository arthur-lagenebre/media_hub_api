using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using MediaHub.Contract;
using MediaHub.Data;
using MediaHub.Http;
using MediaHub.Playback;
using Microsoft.Data.Sqlite;

namespace MediaHub.Suggestions;

/// <summary>Le lien d'un signalement vers la fiche ; `Entry` n'y est que si le fichier existe encore.</summary>
public sealed record SuggestionLink(string Item, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Entry);

/// <summary>Une suggestion telle que son auteur la lit.</summary>
public record SuggestionView(long Id, string Category, string Text, string Status, string Reply, long Created, long Updated, string Item, string Entry, string Cause, string Subject, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SuggestionLink? Link);

public sealed record SuggestionAuthor(string Id, string Name);

/// <summary>Une suggestion telle que l'administrateur la lit : avec son auteur et, pour un signalement, la dernière décision de lecture.</summary>
public sealed record AdminSuggestionView : SuggestionView
{
    public AdminSuggestionView(SuggestionView suggestion, SuggestionAuthor user, JsonNode? context) : base(suggestion) => (User, Context) = (user, context);

    public SuggestionAuthor User { get; }
    [Shapes(typeof(DecisionContext))] public JsonNode? Context { get; }
}

/// <summary>Le titre qu'un signalement désigne, vérifié : l'élément, le fichier (vide pour tout l'élément), le titre tel que l'auteur le voyait et sa dernière décision de lecture.</summary>
public sealed record ReportTarget(string Item, string Entry, string Subject, JsonObject? Context);

/// <summary>Les idées et les signalements envoyés à l'administrateur ; un compte ne lit que les siens.</summary>
public sealed class SuggestionStore(Database db)
{
    private const int MaxReplyLength = 500;
    private const int MaxTextLength = 1000;
    private const int MaxSubjectLength = 200;
    private const string Select = "SELECT s.*, COALESCE(u.name, '') AS name, i.lib AS item_lib, e.id AS entry_found FROM suggestions s LEFT JOIN users u ON u.id=s.user_id LEFT JOIN items i ON i.id=s.item_id LEFT JOIN entries e ON e.id=s.entry_id AND e.item_id=s.item_id ";

    private static readonly string[] Categories = ["evolution", "improvement", "bug", "other"];
    private static readonly string[] Statuses = ["new", "planned", "done", "declined"];
    private static readonly string[] Causes = ["image", "sound", "subtitles", "playback", "other"];

    /// <summary>Les suggestions du compte, la plus récente d'abord ; `visible` décide du lien vers la fiche.</summary>
    public List<SuggestionView> Mine(string userId, HashSet<string>? visible) => db.Query(Select + "WHERE s.user_id=@1 ORDER BY s.created DESC, s.id DESC", x => View(x, visible), userId);

    public List<AdminSuggestionView> All(string? status, string? category, bool reportsOnly)
    {
        if (status is not null)
            CheckStatus(status);

        if (category is not null && !Categories.Contains(category))
            throw new HttpError(400, "catégorie inconnue (evolution, improvement, bug ou other)");

        return db.Query(Select + "WHERE (@1 IS NULL OR s.status=@1) AND (@2 IS NULL OR s.category=@2) AND (@3=0 OR s.cause!='') ORDER BY s.created DESC, s.id DESC", AdminView, status, category, reportsOnly ? 1 : 0);
    }

    /// <summary>Le compte propose une amélioration ({category, text}) ; avec `target`, c'est un signalement : la catégorie est `bug`, la cause obligatoire et le texte facultatif. Rend la suggestion telle que son auteur la lit.</summary>
    public SuggestionView Create(string userId, RequestBody body, HashSet<string>? visible, ReportTarget? target)
    {
        string? category = target is null ? RequestBody.AsText(body["category"]) : "bug";

        if (!Categories.Contains(category))
            throw new HttpError(400, "catégorie inconnue (evolution, improvement, bug ou other)");

        string cause = target is null ? string.Empty : RequestBody.AsText(body["cause"]) is string given && Causes.Contains(given) ? given : throw new HttpError(400, "la cause est obligatoire (image, sound, subtitles, playback ou other)");
        string text = body["text"] is JsonNode node ? CleanText(node) : string.Empty;

        if (target is null && text.Length == 0)
            throw new HttpError(400, "le texte est vide");

        string context = target?.Context is JsonObject found ? found.ToJsonString(Reply.Options) : string.Empty;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        return db.Write(connection =>
        {
            connection.Execute("INSERT INTO suggestions(user_id, category, text, status, reply, created, updated, item_id, entry_id, cause, subject, context) VALUES(@1,@2,@3,'new','',@4,@4,@5,@6,@7,@8,@9)", userId, category, text, now, target?.Item ?? string.Empty, target?.Entry ?? string.Empty, cause, target?.Subject ?? string.Empty, context);
            long id = connection.Number("SELECT last_insert_rowid()");

            return connection.One(Select + "WHERE s.id=@1", x => View(x, visible), id)!;
        });
    }

    /// <summary>Le titre signalé tel que l'auteur le voyait : « Élément · Fichier » pour un épisode ou une piste, l'élément seul sinon ; borné.</summary>
    public static string SubjectOf(string item, string entry) => Lenient.Cut(entry.Length > 0 ? $"{item} · {entry}" : item, MaxSubjectLength);

    /// <summary>Donne un état et, s'il est fourni, une réponse ; sans elle, celle d'avant reste.</summary>
    public AdminSuggestionView SetStatus(long id, string? status, JsonNode? reply)
    {
        CheckStatus(status);
        string? text = reply is null ? null : CleanReply(reply);

        return db.Write(connection =>
        {
            connection.Execute("UPDATE suggestions SET status=@1, reply=COALESCE(@2, reply), updated=@3 WHERE id=@4", status, text, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), id);

            return connection.One(Select + "WHERE s.id=@1", AdminView, id) ?? throw Unknown();
        });
    }

    /// <summary>L'auteur retire la sienne, l'administrateur n'importe laquelle ; celle d'un autre répond comme une inconnue.</summary>
    public void Delete(long id, string userId, bool isAdmin)
    {
        if (db.Execute("DELETE FROM suggestions WHERE id=@1 AND (@2=1 OR user_id=@3)", id, isAdmin ? 1 : 0, userId) == 0)
            throw Unknown();
    }

    private static SuggestionView View(SqliteDataReader row, HashSet<string>? visible)
    {
        SuggestionLink? link = row.TextOrNull("item_lib") is string library && (visible is null || visible.Contains(library)) ? new SuggestionLink(row.Text("item_id"), row.TextOrNull("entry_found")) : null;

        return new SuggestionView(row.Long("id"), row.Text("category"), row.Text("text"), row.Text("status"), row.Text("reply"), row.Long("created"), row.Long("updated"), row.Text("item_id"), row.Text("entry_id"), row.Text("cause"), row.Text("subject"), link);
    }

    private static AdminSuggestionView AdminView(SqliteDataReader row) => new(View(row, null), new SuggestionAuthor(row.Text("user_id"), row.Text("name")), row.Text("context") is { Length: > 0 } context ? JsonNode.Parse(context) : null);

    private static void CheckStatus(string? status)
    {
        if (!Statuses.Contains(status))
            throw new HttpError(400, "statut inconnu (new, planned, done ou declined)");
    }

    private static string CleanReply(JsonNode reply)
    {
        string text = Lenient.Strip(RequestBody.AsText(reply) ?? throw new HttpError(400, "réponse : un texte est attendu"));

        return CaseFolding.Length(text) <= MaxReplyLength ? text : throw new HttpError(400, $"réponse trop longue ({MaxReplyLength} caractères au plus)");
    }

    private static string CleanText(JsonNode text)
    {
        string clean = Lenient.Strip(RequestBody.AsText(text) ?? throw new HttpError(400, "texte : un texte est attendu"));

        return CaseFolding.Length(clean) <= MaxTextLength ? clean : throw new HttpError(400, $"texte trop long ({MaxTextLength} caractères au plus)");
    }

    private static HttpError Unknown() => new(404, "suggestion inconnue");
}
