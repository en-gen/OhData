using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OhData;

namespace OhData.Server.Benchmarks.Benchmarks;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(PolyDerivedKid), "d")]
public class PolyKid
{
    public int Id { get; set; }
    public int ParentId { get; set; }
    public string Name { get; set; } = "";
}

public sealed class PolyDerivedKid : PolyKid
{
    public string Sparkle { get; set; } = "";
}

internal sealed class PolyPlainKid
{
    public int Id { get; set; }
    public int ParentId { get; set; }
    public string Name { get; set; } = "";
}

internal sealed class PolyParent
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? SuperId { get; set; }
    public List<PolyParent> Subs { get; set; } = new();
    public List<PolyKid> Kids { get; set; } = new();
    public List<PolyPlainKid> PlainKids { get; set; } = new();
}

internal sealed class PolyDbContext : DbContext
{
    public PolyDbContext(DbContextOptions<PolyDbContext> options) : base(options) { }
    public DbSet<PolyParent> PolyParents => Set<PolyParent>();
    public DbSet<PolyKid> PolyKids => Set<PolyKid>();
    public DbSet<PolyPlainKid> PolyPlainKids => Set<PolyPlainKid>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<PolyParent>().HasMany(p => p.Kids).WithOne().HasForeignKey(k => k.ParentId);
        b.Entity<PolyParent>().HasMany(p => p.Subs).WithOne().HasForeignKey(p => p.SuperId);
        b.Entity<PolyParent>().HasMany(p => p.PlainKids).WithOne().HasForeignKey(k => k.ParentId);
        b.Entity<PolyDerivedKid>();
    }
}

internal sealed class PolyParentProfile : EntitySetProfile<int, PolyParent>
{
    public PolyParentProfile(PolyDbContext db) : base(x => x.Id)
    {
        EntitySetName = "PolyParents";
        ExpandEnabled = true;
        OrderByEnabled = true;
        GetQueryable = () => db.PolyParents.AsQueryable();
        HasMany(x => x.Kids);
        HasMany(x => x.PlainKids);
        HasMany(x => x.Subs);
    }
}

/// <summary>
/// #740: an expand whose TARGET is a TPH hierarchy (Include path) against the same shape on a
/// non-polymorphic target (member-init pushdown). The model types are public so the derived type is in the EDM.
/// Config is copied from <see cref="BareExpandCeilingBenchmarks"/>; read its remarks first.
/// </summary>
[Config(typeof(PolyBenchmarkConfig))]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[MemoryDiagnoser]
public class PolymorphicExpandBenchmarks
{
    private sealed class PolyBenchmarkConfig : ManualConfig
    {
        public PolyBenchmarkConfig()
        {
            AddJob(Job.Default
                .WithInvocationCount(32)
                .WithUnrollFactor(1)
                .WithMinWarmupCount(50)
                .WithMaxWarmupCount(100)
                .WithIterationCount(30));
        }
    }

    private const int ParentCount = 20;

    [Params(5, 50)]
    public int KidsPerParent { get; set; }

    private const string PolyUrl = "PolyParents?$orderby=Id&$top=20&$expand=Kids";
    private const string LevelsUrl = "PolyParents?$orderby=Id&$top=20&$expand=Subs($levels=2)";
    private const string PolyLevelsUrl = "PolyParents?$orderby=Id&$top=20&$expand=Kids,Subs($levels=2)";
    private const string PlainUrl = "PolyParents?$orderby=Id&$top=20&$expand=PlainKids";

    private WebApplication _app = null!;
    private SqliteConnection _connection = null!;
    private HttpClient _client = null!;

    [GlobalSetup]
    public async Task Setup()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        _connection.Open();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddLogging(b => b.ClearProviders());
        builder.Services.AddDbContext<PolyDbContext>(o => o.UseSqlite(_connection));
        builder.Services.AddOhData(o =>
        {
            o.WithPrefix(BenchmarkHosts.Prefix);
            o.AddEntitySetProfile<PolyParentProfile>();
        });
        _app = builder.Build();
        _app.MapOhData();
        await _app.StartAsync();

        using (IServiceScope scope = _app.Services.CreateScope())
        {
            PolyDbContext db = scope.ServiceProvider.GetRequiredService<PolyDbContext>();
            await db.Database.EnsureCreatedAsync();
            int id = 1;
            for (int p = 1; p <= ParentCount; p++)
            {
                db.PolyParents.Add(new PolyParent { Id = p, Name = $"Parent {p}", SuperId = p > 1 ? p - 1 : null });
                await db.SaveChangesAsync();
                for (int k = 0; k < KidsPerParent; k++, id++)
                {
                    db.PolyKids.Add(k % 2 == 0
                        ? new PolyKid { Id = id, ParentId = p, Name = $"Kid {id}" }
                        : new PolyDerivedKid { Id = id, ParentId = p, Name = $"Kid {id}", Sparkle = $"S{id}" });
                    db.PolyPlainKids.Add(new PolyPlainKid { Id = id, ParentId = p, Name = $"Kid {id}" });
                }
            }
            await db.SaveChangesAsync();
        }

        _client = ((IHost)_app).GetTestClient();
        _client.BaseAddress = new Uri(_client.BaseAddress!, "odata/");

        // The polymorphic arms must carry the derived member and its @odata.type, or they measure the wrong path.
        foreach (string url in new[] { LevelsUrl, PolyLevelsUrl })
        {
            using HttpResponseMessage levels = await _client.GetAsync(url);
            string levelsBody = await levels.Content.ReadAsStringAsync();
            if (!levels.IsSuccessStatusCode)
                throw new InvalidOperationException($"{url} returned {(int)levels.StatusCode}.");
            if (url == PolyLevelsUrl && (!levelsBody.Contains("Sparkle") || !levelsBody.Contains("@odata.type")))
                throw new InvalidOperationException($"{url} lost the derived member or @odata.type.");
        }

        foreach (string url in new[] { PolyUrl, PlainUrl })
        {
            using HttpResponseMessage response = await _client.GetAsync(url);
            string body = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"{url} returned {(int)response.StatusCode}: {body}");
            int actual = System.Text.RegularExpressions.Regex.Matches(body, "\"ParentId\":").Count;
            if (actual != ParentCount * KidsPerParent)
                throw new InvalidOperationException($"{url} returned {actual} kid rows, expected {ParentCount * KidsPerParent}.");
            if (url == PolyUrl && (!body.Contains("Sparkle") || !body.Contains("@odata.type")))
                throw new InvalidOperationException($"{url} lost the derived member or @odata.type.");
        }
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _connection.Dispose();
    }

    [Benchmark(Baseline = true), BenchmarkCategory("PolymorphicExpand")]
    public Task<string> NonPolymorphicTarget() => GetAsync(PlainUrl);

    [Benchmark, BenchmarkCategory("PolymorphicExpand")]
    public Task<string> PolymorphicTarget() => GetAsync(PolyUrl);

    [Benchmark, BenchmarkCategory("PolymorphicExpand")]
    public Task<string> LevelsOnly_Projection() => GetAsync(LevelsUrl);

    [Benchmark, BenchmarkCategory("PolymorphicExpand")]
    public Task<string> PolymorphicPlusLevels() => GetAsync(PolyLevelsUrl);

    private async Task<string> GetAsync(string url)
    {
        using HttpResponseMessage response = await _client.GetAsync(url);
        return await response.Content.ReadAsStringAsync();
    }
}
