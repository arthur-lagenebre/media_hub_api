"""Écrit src/Data/Schema.cs depuis le schéma du hub Python : le texte des CREATE, gardé par SQLite dans sqlite_master, doit être identique."""

import sys
from pathlib import Path

import hub.db as db
import hub.requests as requests
import hub.suggestions as suggestions


def literal(text):
    """Une chaîne C# ordinaire : les fins de ligne restent \\n quel que soit le fichier."""
    escaped = text.replace("\\", "\\\\").replace('"', '\\"').replace("\r", "\\r").replace("\n", "\\n").replace("\t", "\\t")
    return f'"{escaped}"'


def strings(values):
    return "[" + ", ".join(literal(x) for x in values) + "]"


def main(target):
    lines = ["namespace MediaHub.Data;", "",
             "/// <summary>Le schéma de hub.db, recopié du hub Python par parity/schema_cs.py : ne pas modifier à la main.</summary>",
             "public static class Schema", "{",
             f"    public const int Version = {db.SCHEMA_VERSION};", "",
             "    /// <summary>Toutes les tables, jouées à chaque démarrage (CREATE IF NOT EXISTS).</summary>",
             f"    public const string Script = {literal(db.SCHEMA)};", "",
             f"    public const string Ratings = {literal(db.RATINGS_TABLE)};", "",
             f"    public static readonly string[] RequestTables = {strings(requests.TABLES)};", "",
             f"    public const string NewRequests = {literal(requests.requests_table('requests_new'))};", "",
             f"    public static readonly string[] RequestIndexes = {strings(requests.REQUEST_INDEXES)};", "",
             f"    public static readonly string[] SuggestionTables = {strings(suggestions.TABLES)};", "",
             "    public static readonly (string Column, string Definition)[] ReportColumns = [" + ", ".join(f"({literal(k)}, {literal(v)})" for k, v in suggestions.REPORT_COLUMNS.items()) + "];",
             "}", ""]
    Path(target).write_bytes("\r\n".join(lines).encode("utf-8"))


if __name__ == "__main__":
    main(sys.argv[1])
