using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

// Shared by Pomelo1093.Ef9 and Pomelo1093.Ef10 via <Compile Include="../Repro.cs" />.
// The two projects differ ONLY in target framework and provider package version.

#if NET10_0_OR_GREATER
const string db = "pomelo1093_ef10";
#else
const string db = "pomelo1093_ef9";
#endif

var cs = $"Server=127.0.0.1;Port=3307;User ID=root;Password=pomelo1093;Database={db};";

Console.WriteLine($"Runtime  : {Environment.Version}");
Console.WriteLine($"EF Core  : {Describe(typeof(DbContext))}");
Console.WriteLine($"Provider : {Describe(typeof(MySqlDbContextOptionsBuilderExtensions))}");

await using var ctx = new ReproContext(cs);
await ctx.Database.EnsureDeletedAsync();
await ctx.Database.EnsureCreatedAsync();

var parent = new Parent { Name = "p1" };
ctx.Parents.Add(parent);
await ctx.SaveChangesAsync();

// A is the shape OpenIddict produces (Token.Application is an optional navigation).
// B and C are the same query against an optional vs. a required navigation, which is
// the difference between a LEFT JOIN and an INNER JOIN in the generated subquery.
await RunAsync("A  optional nav, filter on key      -> LEFT JOIN",
    () => ctx.Children.Where(c => c.Parent!.Id == parent.Id).ExecuteDeleteAsync());

await RunAsync("B  optional nav, filter on property -> LEFT JOIN",
    () => ctx.Children.Where(c => c.Parent!.Name == "p1").ExecuteDeleteAsync());

await RunAsync("C  required nav, filter on property -> INNER JOIN",
    () => ctx.StrictChildren.Where(c => c.Parent.Name == "p1").ExecuteDeleteAsync());

async Task RunAsync(string label, Func<Task<int>> execute)
{
    // Re-seed so every scenario starts from the same state and the row counts compare.
    await ctx.Children.ExecuteDeleteAsync();
    await ctx.StrictChildren.ExecuteDeleteAsync();
    ctx.ChangeTracker.Clear();
    ctx.Children.AddRange(new Child { ParentId = parent.Id }, new Child { ParentId = parent.Id });
    ctx.StrictChildren.AddRange(new StrictChild { ParentId = parent.Id },
                                new StrictChild { ParentId = parent.Id });
    await ctx.SaveChangesAsync();

    Console.WriteLine();
    Console.WriteLine(new string('=', 74));
    Console.WriteLine($"SCENARIO {label}");
    Console.WriteLine(new string('=', 74));

    ctx.LogSql = true;
    try
    {
        var deleted = await execute();
        Console.WriteLine($"RESULT: OK -- no exception, {deleted} row(s) deleted.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"RESULT: THREW {ex.GetType().FullName}");
        Console.WriteLine($"        {ex.Message}");
    }
    ctx.LogSql = false;
}

// Name the assembly, not just the version, so the output evidences which package actually ran.
static string Describe(Type type)
{
    var asm = type.Assembly;
    var version = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? asm.GetName().Version?.ToString()
        ?? "unknown";
    return $"{asm.GetName().Name} {version}";
}

public class Parent
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public List<Child> Children { get; } = new();
    public List<StrictChild> StrictChildren { get; } = new();
}

// Optional navigation: nullable FK -> LEFT JOIN.
public class Child
{
    public int Id { get; set; }
    public int? ParentId { get; set; }
    public Parent? Parent { get; set; }
}

// Required navigation: non-nullable FK -> INNER JOIN.
public class StrictChild
{
    public int Id { get; set; }
    public int ParentId { get; set; }
    public Parent Parent { get; set; } = null!;
}

public class ReproContext(string connectionString) : DbContext
{
    // Only log the ExecuteDelete commands, not the schema/insert noise.
    public bool LogSql;

    public DbSet<Parent> Parents => Set<Parent>();
    public DbSet<Child> Children => Set<Child>();
    public DbSet<StrictChild> StrictChildren => Set<StrictChild>();

    protected override void OnConfiguring(DbContextOptionsBuilder options) => options
        .UseMySql(connectionString, new MySqlServerVersion(new Version(8, 0, 43)))
        .LogTo(sql => { if (LogSql) Console.WriteLine(sql); },
               new[] { RelationalEventId.CommandExecuting })
        .EnableSensitiveDataLogging();
}
