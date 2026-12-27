using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Xunit;
using static HyperCodex.Core.ProjectShelf;

namespace HyperCodex.Core.Tests;

public sealed class ProjectShelfTests : IDisposable
{
    readonly string home = Directory.CreateTempSubdirectory("project-shelf-").FullName;
    readonly string root;
    string Db => Path.Combine(home, ".codex-global-state.sqlite");
    const string Owner = "electron-owner-atoms:sample";
    const string Sections = "sidebar-custom-sections-v3";

    public ProjectShelfTests()
    {
        root = Directory.CreateDirectory(Path.Combine(home, "A & B # 示例")).FullName;
        Run(Db, "CREATE TABLE settings(scope TEXT, key TEXT, value TEXT, PRIMARY KEY(scope,key))");
        Set("global", "local-projects", new {
            a = new { id = "a", name = "Garden", rootPaths = new[] { root, root }, updatedAt = 50L },
            b = new { id = "b", name = "Sketch", rootPaths = new[] { root }, updatedAt = 10L },
            c = new { id = "c", name = "Notes", rootPaths = new[] { Path.Combine(root, "missing") } },
            d = new { id = "d", name = "Invalid", rootPaths = new[] { "relative", "//server/share" } },
            e = new { id = "e", name = "Cloud", rootPaths = new[] { Path.Combine(home, ".chatgpt-projects", "x") } }
        });
    }

    public void Dispose() => Directory.Delete(home, true);

    static void Run(string file, string sql, params string[] args)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource=file, Pooling=false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i=0; i<args.Length; i++) cmd.Parameters.AddWithValue("$p"+i, args[i]);
        cmd.ExecuteNonQuery();
    }

    void Set(string scope, string key, object value) =>
        Run(Db, "INSERT OR REPLACE INTO settings VALUES($p0,$p1,$p2)", scope, key, JsonSerializer.Serialize(value));

    [Fact]
    public void NoAccountKeepsTheLocalCatalogAndDoesNotCreateLoginOrStateFiles()
    {
        var contents = File.ReadAllBytes(Db);
        var model = Assert.Single(Load(home));
        Assert.Empty(model.Groups);
        Assert.Equal(new[] { "a", "b", "c" }, model.Other.Select(p => p.Id));
        Assert.Single(model.Other.First().Roots);
        Assert.Equal(contents, File.ReadAllBytes(Db));
        Assert.Single(Directory.GetFiles(home));
    }

    [Fact]
    public void SignedOutCanReuseExistingLayoutWithoutImportingHostMembershipOrChats()
    {
        Set(Owner, Sections, new { one = new {
            sections = new object[] {
                new { id="s1", name="Later", itemKeys=new[] { "codex:project:a", "codex:project:missing" } },
                new { id="s2", name="Today", hostSectionIds=new { local="private-host" },
                    itemKeys=new[] { "codex:project:a", "codex:thread:local:123", "chatgpt:project:b" } }
            },
            sectionOrder = new[] { "pinned", "custom:s2", "custom:s1" }
        }});
        Set("electron-owner-atoms:signed-out", "flat-project-sidebar-preferences-v1", new {mode="project"});
        var bytes = File.ReadAllBytes(Db);
        var layout = Assert.Single(Load(home));
        Assert.Equal("Today", layout.Groups[0].Name);
        Assert.Equal("a", Assert.Single(layout.Groups[0].Projects).Id);
        Assert.Empty(layout.Groups[1].Projects);
        Assert.Equal(2, layout.Other.Length);
        Assert.DoesNotContain("private-host", JsonSerializer.Serialize(layout));
        Assert.Equal(bytes, File.ReadAllBytes(Db));
    }

    [Fact]
    public void EachLayoutRemainsSelectableAfterAnotherLoginAppears()
    {
        Set(Owner, Sections, new { one = new { sections = new[] {
            new { id="a", name="Reading", itemKeys=new[] { "codex:project:b" } } } } });
        string key = Assert.Single(Load(home)).Key;
        Set("electron-owner-atoms:another", Sections, new { two = new { sections = new[] {
            new { id="q", name="New", itemKeys=new[] { "codex:project:c" } } } } });
        var layouts = Load(home);
        Assert.Equal(2, layouts.Length);
        Assert.False(layouts[0].SameView(layouts[1]));
        Assert.Equal("Reading", layouts.Single(l => l.Key == key).Groups.Single().Name);
        Assert.Equal("New", layouts.Single(l => l.Key != key).Groups.Single().Name);
    }

    [Fact]
    public void IdenticalProjectViewsNeedNoPickerEvenWhenAccountsAndSectionsDiffer()
    {
        Set(Owner, Sections, new { one = new { sections = new[] {
            new { id="one", name="Ideas", itemKeys=new[] { "codex:project:a", "codex:thread:local:456" } } } } });
        Set("electron-owner-atoms:second", Sections, new { two = new { sections = new[] {
            new { id="two", name="Ideas", itemKeys=new[] { "codex:project:a" } } } } });
        var layouts = Load(home);
        Assert.NotEqual(layouts[0].Key, layouts[1].Key);
        Assert.True(layouts[0].SameView(layouts[1]));
        Set(Owner, Sections, new { one = new { sections = new[] {
            new { id="one", name="Ideas", itemKeys=new[] { "codex:project:b" } } } } });
        layouts = Load(home);
        Assert.False(layouts[0].SameView(layouts[1]));
    }

    [Fact]
    public void OlderStateWithoutReadReceiptsKeepsCatalogOrder()
    {
        Set("global", "thread-project-assignments", new {
            t1=new { projectId="b",projectKind="local" }
        });
        Run(Path.Combine(home, "state_5.sqlite"), "CREATE TABLE threads(id TEXT)");
        Assert.Equal("a", Load(home)[0].Other.First().Id);
    }

    [Fact]
    public void PriorityUsesUnreadLocalActivityAndIgnoresArchivedAndCloud()
    {
        Set("global", "thread-project-assignments", new {
            t1=new { projectId="b",projectKind="local" }, t2=new { projectId="a",projectKind="local" },
            t3=new { projectId="c",projectKind="chatgpt" }
        });
        string state=Path.Combine(home, "state_5.sqlite");
        Run(state, """
            CREATE TABLE threads(id TEXT, updated_at INTEGER, source TEXT, archived INTEGER);
            CREATE TABLE thread_read_receipts(thread_id TEXT, first_unread_turn TEXT);
            INSERT INTO threads VALUES ('t1',1,'cli',0),('t2',9,'vscode',1),('t3',99,'cli',0);
            INSERT INTO thread_read_receipts VALUES ('t1','u1'),('t2','u2'),('t3','u3');
            """);
        var result = Assert.Single(Load(home)).Other;
        Assert.Equal("b", Assert.Single(result, p => p.Unread).Id);
        Assert.Equal("b", result.First().Id);
        Run(state, "DELETE FROM thread_read_receipts; UPDATE threads SET archived=0 WHERE id='t2'");
        Assert.Equal("a", Load(home)[0].Other.First().Id);
    }

    [Fact]
    public void OnlyOpensExistingLocalFoldersAsOneEncodedParameter()
    {
        var link = NewChat(root);
        Assert.Equal("codex", link.Scheme);
        Assert.Equal("new", link.Host);
        Assert.Empty(link.Fragment);
        Assert.DoesNotContain("&", link.Query);
        Assert.Equal(root, Uri.UnescapeDataString(link.Query["?path=".Length..]));
        Assert.Throws<DirectoryNotFoundException>(() => NewChat("relative"));
        Assert.Throws<DirectoryNotFoundException>(() => NewChat(@"\\host\share"));
        Assert.Throws<DirectoryNotFoundException>(() => NewChat(Path.Combine(home,"removed")));
    }
}
