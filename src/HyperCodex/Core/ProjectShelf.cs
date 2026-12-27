using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace HyperCodex.Core;

// Read a local project directory independently of the manager's sign-in state.
// No thread bodies, credentials, host IDs or section IDs are copied between profiles.
internal static class ProjectShelf
{
    internal sealed record Project(string Id, string Name, string[] Roots, long Updated, bool Unread);
    internal sealed record Group(string Name, Project[] Projects);
    internal sealed record Layout(string Key, Group[] Groups, Project[] Other)
    {
        // Layouts for different sign-ins may have different IDs but show exactly the same projects.
        public bool SameView(Layout other) => Groups.Length == other.Groups.Length &&
            Groups.Zip(other.Groups).All(pair => pair.First.Name == pair.Second.Name &&
                pair.First.Projects.Select(p => p.Id).SequenceEqual(pair.Second.Projects.Select(p => p.Id))) &&
            Other.Select(p => p.Id).SequenceEqual(other.Other.Select(p => p.Id));

        public override string ToString() => Groups.Length == 0 ? "本机项目" :
            $"{Groups.Length} 个分区 · {Groups.Sum(g => g.Projects.Length)} 个项目 · {Key[..6]} · {string.Join("、", Groups.Take(2).Select(g => g.Name))}";
    }

    public static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA query_only=ON; PRAGMA trusted_schema=OFF";
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    static string Text(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) &&
        v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static IEnumerable<JsonElement> Items(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var v) &&
        v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

    static IEnumerable<string> Strings(JsonElement obj, string key) =>
        Items(obj, key).Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString());

    // Only hand a local, absolute directory to the registered Codex protocol.
    public static bool IsLocal(string path) => !string.IsNullOrWhiteSpace(path)
        && Path.IsPathFullyQualified(path) && !path.StartsWith(@"\\", StringComparison.Ordinal)
        && !path.StartsWith("//", StringComparison.Ordinal) && !path.Any(char.IsControl)
        && !Path.GetFullPath(path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Contains(".chatgpt-projects", StringComparer.OrdinalIgnoreCase);

    public static Uri NewChat(string path)
    {
        if (!IsLocal(path) || !Directory.Exists(path)) throw new DirectoryNotFoundException();
        return new Uri("codex://new?path=" + Uri.EscapeDataString(Path.GetFullPath(path)));
    }

    public static Layout[] Load(string home)
    {
        var projects = new Dictionary<string, Project>();
        var owners = new Dictionary<string, string>();
        var sections = new List<(string Key, JsonElement Value)>();
        using (var db = Open(Path.Combine(home, ".codex-global-state.sqlite")))
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = """
                SELECT scope,key,value FROM settings
                WHERE (scope='global' AND key IN ('local-projects','thread-project-assignments'))
                   OR (scope LIKE 'electron-owner-atoms:%' AND key='sidebar-custom-sections-v3')
                ORDER BY scope,key
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                using var doc = JsonDocument.Parse(r.GetString(2));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var entry in doc.RootElement.EnumerateObject())
                {
                    var value = entry.Value;
                    switch (r.GetString(1))
                    {
                        case "local-projects":
                            string name = Text(value, "name");
                            if (string.IsNullOrWhiteSpace(name) || Text(value, "id") != entry.Name) break;
                            var roots = Strings(value, "rootPaths").Where(IsLocal).Distinct().ToArray();
                            if (roots.Length == 0) break;
                            long timestamp = value.TryGetProperty("updatedAt", out var time)
                                && time.ValueKind == JsonValueKind.Number && time.TryGetInt64(out var ms) ? ms : 0;
                            projects[entry.Name] = new(entry.Name, name, roots, timestamp, false);
                            break;
                        case "thread-project-assignments":
                            if (Text(value, "projectKind") == "local" && Text(value, "projectId") is string id)
                                owners[entry.Name] = id;
                            break;
                        case "sidebar-custom-sections-v3":
                            sections.Add((Fingerprint(r.GetString(0) + "\n" + entry.Name), value.Clone()));
                            break;
                    }
                }
            }
        }
        string state = Path.Combine(home, "state_5.sqlite");
        if (owners.Count != 0 && File.Exists(state)) ReadActivity(state, owners, projects);
        var layouts = new List<Layout>();
        foreach (var (key, value) in sections)
        {
            var remaining = new Dictionary<string, Project>(projects);
            var order = Strings(value, "sectionOrder").ToList();
            int Position(JsonElement section)
            {
                int position = order.IndexOf("custom:" + Text(section, "id"));
                return position < 0 ? int.MaxValue : position;
            }
            var groups = new List<Group>();
            foreach (var group in Items(value, "sections").OrderBy(Position))
            {
                var name = Text(group, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                const string prefix = "codex:project:";
                var members = new List<Project>();
                foreach (var item in Strings(group, "itemKeys"))
                    if (item.StartsWith(prefix, StringComparison.Ordinal) && remaining.Remove(item[prefix.Length..], out var p))
                        members.Add(p);
                groups.Add(new(name, Priority(members)));
            }
            if (groups.Count > 0) layouts.Add(new(key, groups.ToArray(), Priority(remaining.Values)));
        }
        if (layouts.Count == 0) layouts.Add(new("", Array.Empty<Group>(), Priority(projects.Values)));
        return layouts.ToArray();
    }

    static Project[] Priority(IEnumerable<Project> projects) => projects.OrderByDescending(p => p.Unread)
        .ThenByDescending(p => p.Updated).ThenBy(p => p.Name, StringComparer.CurrentCulture).ToArray();

    static void ReadActivity(string path, Dictionary<string, string> owners, Dictionary<string, Project> projects)
    {
        using var db = Open(path);
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT t.id,t.updated_at, r.first_unread_turn IS NOT NULL
            FROM threads t LEFT JOIN thread_read_receipts r ON t.id=r.thread_id
            WHERE t.archived=0 AND t.source IN ('cli','vscode')
            """;
        try
        {
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (owners.TryGetValue(r.GetString(0), out var id) && projects.TryGetValue(id, out var project))
                    projects[id] = project with { Unread = project.Unread || r.GetBoolean(2),
                        Updated = Math.Max(project.Updated, r.GetInt64(1) * 1000L) };
        }
        // Older Codex releases did not expose read receipts. Keep project modification order.
        catch (SqliteException e) when (e.SqliteErrorCode == 1) { }
    }
}
