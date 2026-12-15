using Shouldly;
using TicketFlow.Core.Migrations;

namespace TicketFlow.Tests;

/// <summary>Builds a fake repo on disk: projects, sources, snapshots. Paths use forward slashes.</summary>
internal sealed class EfRepo : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "ticketflow-ef-" + Guid.NewGuid().ToString("N")[..8]);

    public EfRepo() => Directory.CreateDirectory(Root);

    public EfRepo File(string rel, string text)
    {
        var p = Path.Combine(Root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        System.IO.File.WriteAllText(p, text);
        return this;
    }

    public EfRepo Project(string rel, string body = "", string sdk = "Microsoft.NET.Sdk") =>
        File(rel, $"""<Project Sdk="{sdk}"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>{body}</Project>""");

    public static string Refs(params string[] includes) =>
        "<ItemGroup>" + string.Join("", includes.Select(i => $"""<ProjectReference Include="{i}" />""")) + "</ItemGroup>";

    public const string EfDesign = """<ItemGroup><PackageReference Include="Microsoft.EntityFrameworkCore.Design" /></ItemGroup>""";

    public EfRepo Snapshot(string dir, string context, string ns, string usings = "", int migrations = 2)
    {
        File($"{dir}/{context.Split('.')[^1]}ModelSnapshot.cs", $$"""
            {{usings}}
            namespace {{ns}}
            {
                [DbContext(typeof({{context}}))]
                partial class {{context.Split('.')[^1]}}ModelSnapshot : ModelSnapshot { }
            }
            """);
        for (var i = 1; i <= migrations; i++)
            File($"{dir}/2026010{i}000000_M{i}.Designer.cs", $$"""
                namespace {{ns}} { [DbContext(typeof({{context}}))] [Migration("2026010{{i}}000000_M{{i}}")] partial class M{{i}} { } }
                """);
        return this;
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, true); } catch { /* temp */ }
    }
}

public class EfContextDetectorTests
{
    [Fact]
    public void Abstract_base_and_test_copies_are_skipped_and_the_factory_picks_the_migrations_project()
    {
        // agridigital-api's shape: context in Domain (abstract base + concrete), migrations in DataStore, factory in Domain
        using var r = new EfRepo()
            .Project("App.Domain/App.Domain.csproj")
            .File("App.Domain/AppDbContext.cs", "namespace App.Domain;\npublic abstract class AppDbContext : DbContext { }")
            .File("App.Domain/AppData.cs", "namespace App.Domain\n{\n    public class AppData : AppDbContext { }\n}")
            .File("App.Domain/DesignTimeFactory.cs", "namespace App.Domain;\npublic class F : IDesignTimeDbContextFactory<AppData> { }")
            .Project("App.DataStore/App.DataStore.csproj", EfRepo.Refs("../App.Domain/App.Domain.csproj") + EfRepo.EfDesign)
            .Snapshot("App.DataStore/Migrations", "AppData", "App.DataStore.Migrations", "using App.Domain;", migrations: 3)
            .Project("App.API/App.API.csproj", EfRepo.Refs("../App.DataStore/App.DataStore.csproj"), "Microsoft.NET.Sdk.Web")
            .File("App.API/Startup.cs", """namespace App.API; class Startup { void C() { o.UseSqlServer(cs, b => b.MigrationsAssembly("App.DataStore")); } }""")
            .Project("App.API.UnitTests/App.API.UnitTests.csproj", """<ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" /></ItemGroup>""")
            .File("App.API.UnitTests/AppData.cs", "namespace App.API.UnitTests;\npublic class AppData : App.Domain.AppData { }");

        var d = EfContextDetector.Detect("api", r.Root);

        var c = d.Contexts.ShouldHaveSingleItem();
        c.Id.ShouldBe("App.Domain.AppData");
        c.ContextProject.ShouldBe("App.Domain/App.Domain.csproj");
        c.MigrationsProject.ShouldBe("App.DataStore/App.DataStore.csproj");
        c.StartupProject.ShouldBe("App.DataStore/App.DataStore.csproj");
        c.StartupRule.ShouldContain("App.Domain/DesignTimeFactory.cs");
        c.Migrations.ShouldBe(3);
        c.Notes.ShouldBeEmpty();
    }

    [Fact]
    public void Two_contexts_each_with_their_own_factory()
    {
        // orgs-and-users' shape: DataStore and DataStore_V2, both declaring their context in OrgsUsersContext.cs
        using var r = new EfRepo()
            .Project("DataStore/DataStore.csproj", EfRepo.EfDesign)
            .File("DataStore/OrgsUsersContext.cs", "namespace DataStore\n{\n    public class OrgsUsersContext : DbContext, IUnitOfWork { }\n}")
            .File("DataStore/DesignTimeFactory.cs", "namespace DataStore { class F : IDesignTimeDbContextFactory<OrgsUsersContext> { } }")
            .Snapshot("DataStore/Migrations", "OrgsUsersContext", "DataStore.Migrations")
            .Project("DataStore_V2/DataStore_V2.csproj", EfRepo.EfDesign)
            .File("DataStore_V2/OrgsUsersContext.cs", "namespace DataStore_V2\n{\n    public class OrgsUsersContextV2 : DbContext { }\n}")
            .File("DataStore_V2/DesignTimeFactory.cs", "namespace DataStore_V2 { class F : IDesignTimeDbContextFactory<OrgsUsersContextV2> { } }")
            .Snapshot("DataStore_V2/Migrations", "OrgsUsersContextV2", "DataStore_V2.Migrations", migrations: 4)
            .Project("Api/Api.csproj", EfRepo.Refs("../DataStore/DataStore.csproj", "../DataStore_V2/DataStore_V2.csproj"), "Microsoft.NET.Sdk.Web")
            .File("Api/Startup.cs", """class S { void C() { b.MigrationsAssembly("DataStore"); b.MigrationsAssembly("DataStore_V2"); } }""");

        var d = EfContextDetector.Detect("ous", r.Root);

        d.Contexts.Select(c => (c.Id, c.StartupProject, c.Migrations)).ShouldBe(
        [
            ("DataStore.OrgsUsersContext", "DataStore/DataStore.csproj", 2),
            ("DataStore_V2.OrgsUsersContextV2", "DataStore_V2/DataStore_V2.csproj", 4),
        ]);
    }

    [Fact]
    public void Without_a_factory_the_project_calling_MigrationsAssembly_is_the_startup()
    {
        using var r = new EfRepo()
            .Project("Data/Data.csproj", EfRepo.EfDesign)
            .File("Data/ShopContext.cs", "namespace Shop.Data; public sealed class ShopContext : DbContext { }")
            .Snapshot("Data/Migrations", "ShopContext", "Shop.Data.Migrations", "using Shop.Data;")
            .Project("Web/Web.csproj", EfRepo.Refs("../Data/Data.csproj"), "Microsoft.NET.Sdk.Web")
            .Project("Worker/Worker.csproj", EfRepo.Refs("../Data/Data.csproj") + "<PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>")
            .File("Worker/Program.cs", """x.UseSqlServer(cs, o => o.MigrationsAssembly("Data"));""");

        var c = EfContextDetector.Detect("shop", r.Root).Contexts.ShouldHaveSingleItem();
        c.StartupProject.ShouldBe("Worker/Worker.csproj");
        c.StartupRule.ShouldContain("MigrationsAssembly(\"Data\")");
    }

    [Fact]
    public void Then_a_web_app_that_references_the_migrations_project_then_the_migrations_project()
    {
        using var r = new EfRepo()
            .Project("Data/Data.csproj")
            .File("Data/ShopContext.cs", "namespace Shop.Data; public class ShopContext : DbContext { }")
            // a factory, but the project can't be a startup project without EF Design: falls through
            .File("Data/Factory.cs", "class F : IDesignTimeDbContextFactory<Shop.Data.ShopContext> { }")
            .Snapshot("Data/Migrations", "ShopContext", "Shop.Data.Migrations")
            .Project("Tool/Tool.csproj", EfRepo.Refs("../Web/Web.csproj") + "<PropertyGroup><OutputType>Exe</OutputType></PropertyGroup>")
            .Project("Web/Web.csproj", EfRepo.Refs("../Data/Data.csproj"), "Microsoft.NET.Sdk.Web");

        EfContextDetector.Detect("shop", r.Root).Contexts.ShouldHaveSingleItem().StartupProject.ShouldBe("Web/Web.csproj");

        System.IO.File.Delete(Path.Combine(r.Root, "Web/Web.csproj"));
        System.IO.File.Delete(Path.Combine(r.Root, "Tool/Tool.csproj"));
        var c = EfContextDetector.Detect("shop", r.Root).Contexts.ShouldHaveSingleItem();
        c.StartupProject.ShouldBe("Data/Data.csproj");
        c.StartupRule.ShouldContain("doesn't reference Microsoft.EntityFrameworkCore.Design");
    }

    [Fact]
    public void Same_class_name_in_two_namespaces_is_resolved_by_the_snapshots_usings()
    {
        using var r = new EfRepo()
            .Project("Old/Old.csproj")
            .File("Old/Ctx.cs", "namespace Legacy.Data; public class Ctx : DbContext { }")
            .Project("New/New.csproj", EfRepo.EfDesign)
            .File("New/Ctx.cs", "namespace Current.Data; public class Ctx : DbContext { }")
            .Snapshot("New/Migrations", "Ctx", "Current.Migrations", "using Current.Data;");

        var c = EfContextDetector.Detect("x", r.Root).Contexts.ShouldHaveSingleItem();
        c.Id.ShouldBe("Current.Data.Ctx");
        c.ContextProject.ShouldBe("New/New.csproj");
    }

    [Fact]
    public void A_qualified_typeof_names_the_namespace()
    {
        using var r = new EfRepo()
            .Project("Data/Data.csproj", EfRepo.EfDesign)
            .File("Data/A.cs", "namespace One; public class Ctx : DbContext { }")
            .File("Data/B.cs", "namespace Two; public class Ctx : DbContext { }")
            .Snapshot("Data/Migrations", "Two.Ctx", "Data.Migrations");

        EfContextDetector.Detect("x", r.Root).Contexts.ShouldHaveSingleItem().Id.ShouldBe("Two.Ctx");
    }

    [Fact]
    public void A_factorys_environment_variables_are_found()
    {
        EfContextDetector.FactoryEnvironmentVariables("""
            class F : IDesignTimeDbContextFactory<Ctx>
            {
                private const string EnvVar = "OrgsUsersDbConnection";
                public Ctx CreateDbContext(string[] args)
                {
                    var cs = Environment.GetEnvironmentVariable(EnvVar) ?? Environment.GetEnvironmentVariable("FALLBACK_DB");
                    var other = config.GetConnectionString("Default");
                    var unknown = Environment.GetEnvironmentVariable(Settings.Name);
                    var keyed = configuration["Db:Main"] ?? configuration.GetValue<string>(Keys.Shared) ?? args[0];
                    var read = Read("LEGACY_SQL_CONN") ?? Read("SomethingElse") ?? Read($"{x}Db");
                    throw new InvalidOperationException("The database connection string was not set");
                }
            }
            """, ["static class Keys { public const string Shared = \"SHARED_DB\"; }"])
            .ShouldBe(["OrgsUsersDbConnection", "FALLBACK_DB", "ConnectionStrings__Default", "Db__Main", "SHARED_DB", "LEGACY_SQL_CONN"]);

        EfCli.MissingEnvironmentVariable(["error:   Unable to create a 'DbContext' of type 'D.Ctx'. The exception 'The connection string was not set in the 'ShopDbConnection' environment variable.' was thrown"])
            .ShouldBe("ShopDbConnection");
        EfCli.MissingEnvironmentVariable(["error:   Environment variable \"SHOP:DB\" is required"]).ShouldBe("SHOP__DB");
        EfCli.MissingEnvironmentVariable(["error:   Build failed."]).ShouldBeNull();

        using var r = new EfRepo()
            .Project("Data/Data.csproj", EfRepo.EfDesign)
            .File("Data/Ctx.cs", "namespace D; public class Ctx : DbContext { }")
            .File("Data/Factory.cs", """namespace D; class F : IDesignTimeDbContextFactory<Ctx> { Ctx C() => new(Environment.GetEnvironmentVariable("SHOP_DB")); }""")
            .Snapshot("Data/Migrations", "Ctx", "D.Migrations", "using D;");
        EfContextDetector.Detect("x", r.Root).Contexts.Single().EnvironmentVariables.ShouldBe(["SHOP_DB"]);
    }

    [Fact]
    public void No_snapshot_means_no_contexts_and_a_user_override_wins()
    {
        using var empty = new EfRepo().Project("Lib/Lib.csproj").File("Lib/Ctx.cs", "class Ctx : DbContext { }");
        var none = EfContextDetector.Detect("lib", empty.Root);
        none.Contexts.ShouldBeEmpty();
        none.Notes.ShouldHaveSingleItem().ShouldContain("No EF Core migrations");

        using var r = new EfRepo()
            .Project("Data/Data.csproj", EfRepo.EfDesign)
            .File("Data/Ctx.cs", "namespace D; public class Ctx : DbContext { }")
            .Snapshot("Data/Migrations", "Ctx", "D.Migrations", "using D;")
            .Project("Api/Api.csproj", EfRepo.Refs("../Data/Data.csproj"), "Microsoft.NET.Sdk.Web");
        var c = EfContextDetector.Detect("x", r.Root, new Dictionary<string, string> { ["D.Ctx"] = "Data/Data.csproj" }).Contexts.Single();
        c.StartupProject.ShouldBe("Data/Data.csproj");
        c.StartupOverridden.ShouldBeTrue();
        c.StartupRule.ShouldBe("Chosen by you");

        var gone = EfContextDetector.Detect("x", r.Root, new Dictionary<string, string> { ["D.Ctx"] = "Nope/Nope.csproj" }).Contexts.Single();
        gone.StartupProject.ShouldBe("Api/Api.csproj");
        gone.Notes.ShouldHaveSingleItem().ShouldContain("no longer exists");
    }
}

public class EfCliTests
{
    [Fact]
    public void Migrations_list_json_is_read_from_the_data_lines()
    {
        List<string> lines =
        [
            "info:    Build started...",
            "info:    Build succeeded.",
            "data:    [",
            "data:      {",
            "data:        \"id\": \"20260101000000_Initial\",",
            "data:        \"name\": \"Initial\",",
            "data:        \"safeName\": \"Initial\",",
            "data:        \"applied\": true",
            "data:      },",
            "data:      { \"id\": \"20260102000000_AddRegion\", \"name\": \"AddRegion\", \"safeName\": \"AddRegion\", \"applied\": false }",
            "data:    ]",
        ];
        EfCli.ParseList(lines).ShouldBe([new EfMigration("20260101000000_Initial", "Initial", true), new EfMigration("20260102000000_AddRegion", "AddRegion", false)]);

        EfCli.ParseList(["data:    [ { \"id\": \"1_A\", \"name\": \"A\", \"applied\": null } ]"]).Single().Applied.ShouldBeNull();
        Should.Throw<FormatException>(() => EfCli.ParseList(["info:    nothing"]));
    }

    [Fact]
    public void Failures_are_explained()
    {
        EfCli.Failure("List", new EfRunResult(1, false, ["Could not execute because the specified command or file was not found."]))
            .ShouldContain("dotnet tool install --global dotnet-ef");
        EfCli.Failure("List", new EfRunResult(1, false, ["info:    Build started...", "error:   Build failed. Use dotnet build to see the errors."]))
            .ShouldContain("the build failed");
        EfCli.Failure("List", new EfRunResult(1, false, ["error:   Login failed for user 'x'."])).ShouldBe("List failed (exit code 1).\nLogin failed for user 'x'.");
        EfCli.Failure("List", new EfRunResult(-1, true, [])).ShouldContain("timed out");
    }

    [Fact]
    public void Secrets_never_reach_the_command_line_shown_or_the_log()
    {
        const string cs = "Server=tcp:db.example,1433;Database=shop;User Id=app;Password=S3cret!pw;";
        var redact = new Redactor(SqlTarget.Secrets(cs));
        var args = new List<string> { "migrations", "list", "--connection", cs, "--context", "D.Ctx" };
        EfCli.Display(args, redact).ShouldBe("dotnet ef migrations list --connection *** --context D.Ctx");
        redact.Apply("error:   bad password S3cret!pw in 'Password=S3cret!pw'").ShouldBe("error:   bad password *** in 'Password=***'");
    }

    /// <summary>
    /// TICKETFLOW_LIVE_EF=C:\code\some-repo runs the real dotnet ef (with --no-connect: no database is touched) for every
    /// detected context of that repo: it builds, the JSON list parses and matches the migrations on disk, and the
    /// connection string's password never shows up in the output.
    /// </summary>
    [Fact]
    public async Task Live_ef_list_without_a_database()
    {
        var repo = Environment.GetEnvironmentVariable("TICKETFLOW_LIVE_EF");
        if (string.IsNullOrWhiteSpace(repo)) return;
        const string cs = "Server=nowhere.invalid;Database=x;User Id=u;Password=NotARealPw1;";
        var redact = new Redactor(SqlTarget.Secrets(cs));
        var contexts = EfContextDetector.Detect("live", repo).Contexts;
        contexts.ShouldNotBeEmpty();
        var failures = new List<string>();
        foreach (var c in contexts)
        {
            List<string> args = ["migrations", "list", "--json", "--no-connect", .. EfCli.Common(repo, c, cs, build: true)];
            var (r, log) = await EfCli.RunAsync(new DotnetEfRunner(), repo, args, c, cs, redact, TimeSpan.FromMinutes(10), CancellationToken.None);
            log.ShouldNotContain(l => l.Contains("NotARealPw1"));
            if (!r.Ok)
            {
                failures.Add($"{EfCli.Failure(c.Id, r)}\nEnvironment variables set: {string.Join(", ", c.EnvironmentVariables)}; startup rule: {c.StartupRule}" +
                             $"\n{string.Join("\n", log.Where(l => l.StartsWith('>')))}");
                continue;
            }
            var list = EfCli.ParseList(r.Lines);
            list.Count.ShouldBe(c.Migrations, c.Id);
            list.ShouldAllBe(m => m.Applied == null);
        }
        failures.ShouldBeEmpty(string.Join("\n\n", failures));
    }

    [Fact]
    public void Targets_describe_where_a_connection_string_points()
    {
        SqlTarget.Describe("Server=db1;Database=shop;User Id=app;Password=x").ShouldBe(new DbTarget("db1", "shop", "app"));
        SqlTarget.Describe("Data Source=.;Initial Catalog=dev;Integrated Security=true").User.ShouldBe("Windows login");
        SqlTarget.Describe("this is not one").Error.ShouldNotBeNull();
    }
}

public class DbConnectionStoreTests
{
    [Fact]
    public void Environments_are_captured_per_repo_and_context_and_stored_encrypted()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ticketflow-dbc-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new DbConnectionStore(Path.Combine(dir, "db-connections.json"));
            const string repo = @"C:\code\ous";
            store.SetConnection(repo, "Dev", "DataStore.Ctx", "Server=dev;Database=ous;User Id=u;Password=DevSecret1", null);
            store.SetConnection(repo, "dev", "DataStore_V2.Ctx", "Server=dev;Database=ous2;User Id=u;Password=DevSecret2", null);
            store.SetConnection(repo, "Preprod", "DataStore.Ctx", "Server=pp;Database=ous;User Id=u;Password=PpSecret", null);

            var envs = store.Environments(@"c:\CODE\ous\");
            envs.Select(e => (e.Name, e.Protected)).ShouldBe([("Dev", false), ("Preprod", true)]);
            envs[0].Targets.Keys.ShouldBe(["DataStore.Ctx", "DataStore_V2.Ctx"], ignoreOrder: true);
            envs[0].Targets["DataStore_V2.Ctx"].Database.ShouldBe("ous2");
            store.Connection(repo, "DEV", "DataStore.Ctx").ShouldBe("Server=dev;Database=ous;User Id=u;Password=DevSecret1");
            store.Connection(repo, "Preprod", "DataStore_V2.Ctx").ShouldBeNull();
            store.IsProtected(repo, "Preprod").ShouldBeTrue();

            if (OperatingSystem.IsWindows())
                File.ReadAllText(store.FilePath).ShouldNotContain("Secret");

            new DbConnectionStore(store.FilePath).Connection(repo, "Dev", "DataStore_V2.Ctx").ShouldEndWith("DevSecret2");

            store.SetProtected(repo, "Preprod", false);
            store.RemoveEnvironment(repo, "dev");
            var left = store.Environments(repo).ShouldHaveSingleItem();
            (left.Name, left.Protected).ShouldBe(("Preprod", false));
            Should.Throw<ArgumentException>(() => store.SetConnection(repo, "  ", "X", "Server=a", null));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* temp */ }
        }
    }
}

/// <summary>Plays dotnet ef: answers "migrations list" from <see cref="Applied"/>, and "database update" by applying up to the target.</summary>
internal sealed class FakeEf(List<string> all) : IEfRunner
{
    public HashSet<string> Applied { get; } = [];
    public List<List<string>> Calls { get; } = [];
    public List<IReadOnlyDictionary<string, string>> Environments { get; } = [];
    public bool UnknownApplied { get; set; }
    public bool FailUpdateAfterFirst { get; set; }

    /// <summary>Plays a design-time factory that reads a variable whose name isn't visible in its source.</summary>
    public string? RequiredEnvironmentVariable { get; set; }

    public Task<EfRunResult> RunAsync(string cwd, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> environment, Redactor redact,
        TimeSpan timeout, CancellationToken ct)
    {
        Calls.Add(args.ToList());
        Environments.Add(environment.ToDictionary());
        if (RequiredEnvironmentVariable is { } required && !environment.ContainsKey(required))
            return Task.FromResult(new EfRunResult(1, false,
                [$"error:   Unable to create a 'DbContext' of type 'X'. The exception 'The connection string was not set in the '{required}' environment variable.' was thrown"]));
        if (args[0] == "migrations" && args[1] == "list")
        {
            var json = "[" + string.Join(",", all.Select(id =>
                $$"""{"id":"{{id}}","name":"{{id.Split('_')[1]}}","applied":{{(UnknownApplied ? "null" : Applied.Contains(id) ? "true" : "false")}}}""")) + "]";
            List<string> lines = ["info:    Build started...", "data:    " + json];
            if (UnknownApplied) lines.Insert(1, "warn:    An error occurred while accessing the database. Continuing without the information provided by the database.");
            return Task.FromResult(new EfRunResult(0, false, lines.Select(redact.Apply).ToList()));
        }
        if (args[0] == "database" && args[1] == "update")
        {
            var target = args[2];
            foreach (var id in all)
            {
                if (FailUpdateAfterFirst && Applied.Count > 0 && !Applied.Contains(id))
                    return Task.FromResult(new EfRunResult(1, false, ["error:   There is already an object named 'Region' in the database."]));
                Applied.Add(id);
                if (id == target) break;
            }
            return Task.FromResult(new EfRunResult(0, false, ["info:    Done."]));
        }
        if (args[0] == "migrations" && args[1] == "script")
        {
            File.WriteAllText(args[args.ToList().IndexOf("--output") + 1], "CREATE TABLE Region (Id int);");
            return Task.FromResult(new EfRunResult(0, false, []));
        }
        throw new InvalidOperationException("unexpected ef call " + string.Join(' ', args));
    }
}

internal sealed class FakeProbe(FakeEf ef) : ISqlProbe
{
    public string? Error { get; set; }
    public HashSet<string>? Override { get; set; }

    public Task<SqlProbeResult> ProbeAsync(string connectionString, CancellationToken ct) =>
        Task.FromResult(Error is not null
            ? SqlProbeResult.Fail(SqlTarget.Describe(connectionString), Error)
            : new SqlProbeResult(true, SqlTarget.Describe(connectionString), null, Override ?? [.. ef.Applied]));
}

public class MigrationServiceTests
{
    private const string Conn = "Server=sql1;Database=shop;User Id=app;Password=TopSecret99";
    private static readonly List<string> All = ["20260101000000_Initial", "20260102000000_AddRegion", "20260103000000_AddIndex"];

    private static async Task<(Harness H, MigrationService M, FakeEf Ef, FakeProbe Probe)> Setup()
    {
        var h = await Harness.CreateAsync("shop");
        var work = h.Work("shop");
        Directory.CreateDirectory(Path.Combine(work, "Data/Migrations"));
        File.WriteAllText(Path.Combine(work, "Data/Data.csproj"), """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="Microsoft.EntityFrameworkCore.Design" /></ItemGroup></Project>""");
        File.WriteAllText(Path.Combine(work, "Data/ShopContext.cs"), "namespace Shop.Data; public class ShopContext : DbContext { }");
        File.WriteAllText(Path.Combine(work, "Data/Factory.cs"),
            """namespace Shop.Data; class F : IDesignTimeDbContextFactory<ShopContext> { ShopContext C() => new(Environment.GetEnvironmentVariable("SHOP_DB")); }""");
        File.WriteAllText(Path.Combine(work, "Data/Migrations/ShopContextModelSnapshot.cs"),
            "using Shop.Data;\nnamespace Shop.Data.Migrations { [DbContext(typeof(ShopContext))] partial class S : ModelSnapshot { } }");
        var store = new DbConnectionStore(Path.Combine(h.Root, "_cfg", "db-connections.json"));
        store.SetConnection(work, "Prod", "Shop.Data.ShopContext", Conn, null);
        var ef = new FakeEf(All);
        ef.Applied.Add(All[0]);
        var probe = new FakeProbe(ef);
        var m = new MigrationService(h.W, store, ef, probe) { Lease = title => h.Runner.TryLease("migrations", title) };
        return (h, m, ef, probe);
    }

    [Fact]
    public async Task Pending_lists_what_the_database_lacks_without_showing_the_password()
    {
        var (h, m, ef, _) = await Setup();
        await using var _h = h;

        var run = await m.PendingAsync("shop", "Shop.Data.ShopContext", "Prod", CancellationToken.None);

        run.Ok.ShouldBeTrue(run.Error);
        run.Target.ShouldBe(new DbTarget("sql1", "shop", "app"));
        run.Pending.ShouldBe([All[1], All[2]]);
        run.LastApplied.ShouldBe(All[0]);
        var call = ef.Calls.ShouldHaveSingleItem();
        call.ShouldContain(Conn); // dotnet ef itself gets the real connection string
        call[call.IndexOf("--startup-project") + 1].ShouldEndWith(Path.Combine("Data", "Data.csproj"));
        call.ShouldNotContain("--no-build");
        ef.Environments.ShouldHaveSingleItem()["SHOP_DB"].ShouldBe(Conn); // for a factory that reads it instead of --connection
        string.Join("\n", run.Commands.Concat(run.Log)).ShouldNotContain("TopSecret99");
        h.W.RunningOp.ShouldBeNull(); // the op lock is released
    }

    [Fact]
    public async Task A_factory_that_names_a_missing_environment_variable_gets_it_on_a_second_run()
    {
        var (h, m, ef, _) = await Setup();
        await using var _h = h;
        ef.RequiredEnvironmentVariable = "ShopDbConnection";

        var run = await m.PendingAsync("shop", "Shop.Data.ShopContext", "Prod", CancellationToken.None);

        run.Ok.ShouldBeTrue(run.Error);
        ef.Calls.Count.ShouldBe(2);
        ef.Environments[1]["ShopDbConnection"].ShouldBe(Conn);
        run.Log.ShouldContain(l => l.Contains("reads environment variable ShopDbConnection"));
        string.Join("\n", run.Log).ShouldNotContain("TopSecret99");
    }

    [Fact]
    public async Task A_connection_problem_stops_before_dotnet_ef()
    {
        var (h, m, ef, probe) = await Setup();
        await using var _h = h;
        probe.Error = "Access denied: login failed for app on sql1.";

        var run = await m.PendingAsync("shop", "Shop.Data.ShopContext", "Prod", CancellationToken.None);

        run.Ok.ShouldBeFalse();
        run.Error.ShouldBe("Access denied: login failed for app on sql1.");
        ef.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task Ef_that_cannot_read_the_database_or_reads_another_one_is_an_error()
    {
        var (h, m, ef, probe) = await Setup();
        await using var _h = h;

        ef.UnknownApplied = true;
        var unknown = await m.PendingAsync("shop", "Shop.Data.ShopContext", "Prod", CancellationToken.None);
        unknown.Ok.ShouldBeFalse();
        unknown.Error!.ShouldContain("could not read the database");
        unknown.Error!.ShouldContain("An error occurred while accessing the database");

        ef.UnknownApplied = false;
        probe.Override = [.. All]; // the database we connected to has everything; ef says otherwise
        var other = await m.PendingAsync("shop", "Shop.Data.ShopContext", "Prod", CancellationToken.None);
        other.Ok.ShouldBeFalse();
        other.Error!.ShouldContain("ignoring --connection");
        other.Pending.ShouldBeEmpty();
    }

    [Fact]
    public async Task Apply_applies_exactly_what_was_reviewed()
    {
        var (h, m, ef, _) = await Setup();
        await using var _h = h;
        var reviewed = (await m.PendingAsync("shop", "Shop.Data.ShopContext", "Prod", CancellationToken.None)).Pending;

        var run = await m.ApplyAsync("shop", "Shop.Data.ShopContext", "Prod", reviewed[^1], reviewed);

        run.Ok.ShouldBeTrue(run.Error);
        run.Applied.ShouldBe(reviewed);
        run.Pending.ShouldBeEmpty();
        var update = ef.Calls.Single(c => c[0] == "database");
        update[2].ShouldBe(All[2]);
        update.ShouldContain("--no-build");
        m.LastApply.ShouldBeSameAs(run);
        h.W.RunningOp.ShouldBeNull();
    }

    [Fact]
    public async Task Apply_refuses_when_the_pending_list_changed()
    {
        var (h, m, ef, _) = await Setup();
        await using var _h = h;

        var run = await m.ApplyAsync("shop", "Shop.Data.ShopContext", "Prod", All[1], [All[1]]); // a newer one appeared since

        run.Ok.ShouldBeFalse();
        run.Error!.ShouldContain("changed since you looked");
        ef.Calls.ShouldNotContain(c => c[0] == "database");
        ef.Applied.ShouldBe([All[0]]);
    }

    [Fact]
    public async Task A_failed_apply_reports_what_did_get_applied()
    {
        var (h, m, ef, _) = await Setup();
        await using var _h = h;
        ef.Applied.Clear();
        ef.FailUpdateAfterFirst = true;

        var run = await m.ApplyAsync("shop", "Shop.Data.ShopContext", "Prod", All[2], All);

        run.Ok.ShouldBeFalse();
        run.Applied.ShouldBe([All[0]]);
        run.Error!.ShouldContain("There is already an object named 'Region'");
        run.Error!.ShouldContain("Applied before it failed: " + All[0]);
        run.Pending.ShouldBe([All[1], All[2]]);
    }

    [Fact]
    public async Task Script_covers_the_pending_range()
    {
        var (h, m, ef, _) = await Setup();
        await using var _h = h;

        var run = await m.ScriptAsync("shop", "Shop.Data.ShopContext", "Prod", CancellationToken.None);

        run.Ok.ShouldBeTrue(run.Error);
        run.Sql.ShouldBe("CREATE TABLE Region (Id int);");
        var script = ef.Calls.Single(c => c[1] == "script");
        script[2..4].ShouldBe([All[0], All[2]]);
        script.ShouldNotContain("--connection"); // dotnet ef migrations script rejects it
        ef.Calls.Where(c => c[1] == "list").ShouldAllBe(c => c.Contains("--connection"));
    }

    [Fact]
    public async Task Nothing_runs_while_another_operation_holds_the_lock()
    {
        var (h, m, ef, _) = await Setup();
        await using var _h = h;

        using (h.Runner.TryLease("check", "Build & test")!)
        {
            h.Runner.TryLease("migrations", "x").ShouldBeNull();
            await Should.ThrowAsync<MigrationBusyException>(() => m.PendingAsync("shop", "Shop.Data.ShopContext", "Prod", CancellationToken.None));
        }
        ef.Calls.ShouldBeEmpty();
        await Should.ThrowAsync<ArgumentException>(() => m.PendingAsync("shop", "Shop.Data.ShopContext", "Dev", CancellationToken.None));
        await Should.ThrowAsync<ArgumentException>(() => m.PendingAsync("shop", "Nope", "Prod", CancellationToken.None));
    }
}
