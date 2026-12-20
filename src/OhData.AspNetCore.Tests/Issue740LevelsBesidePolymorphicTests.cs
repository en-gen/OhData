using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OhData;
using Xunit;

namespace OhData.AspNetCore.Tests;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(Z740Special), "s")]
public class Z740Kid
{
    public int Id { get; set; }
    public int? ParentId { get; set; }
    public int? BuddyOfId { get; set; }
    public string Name { get; set; } = "";
    public List<Z740Kid> Buddies { get; set; } = new();
    public List<Z740Box> Boxes { get; set; } = new();
}

// Non-polymorphic, with a non-polymorphic self-reference, reached through the polymorphic Kids.
public sealed class Z740Box
{
    public int Id { get; set; }
    public int? KidId { get; set; }
    public int? OuterId { get; set; }
    public List<Z740Box> Inner { get; set; } = new();
}

public sealed class Z740Special : Z740Kid
{
    public string Sparkle { get; set; } = "";
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$kind")]
[JsonDerivedType(typeof(Z740RDerived), "d")]
public class Z740RPoly
{
    public int Id { get; set; }
    public List<Z740Cat> Cats { get; set; } = new();
}

public sealed class Z740RDerived : Z740RPoly
{
    public string Extra { get; set; } = "";
}

public sealed class Z740Cat
{
    public int Id { get; set; }
    public int? RPolyId { get; set; }
    public int? CatOfId { get; set; }
    public List<Z740Cat> Children { get; set; } = new();
}

public sealed class Z740Holder
{
    public int Id { get; set; }
    public List<Z740Parent> Parents { get; set; } = new();
}

public sealed class Z740Parent
{
    public int Id { get; set; }
    public int? HolderId { get; set; }
    public int? SuperId { get; set; }
    public string Tag { get; set; } = "";
    public List<Z740Parent> Subs { get; set; } = new();
    public List<Z740Kid> Kids { get; set; } = new();
}

public sealed class Z740Db : DbContext
{
    public Z740Db(DbContextOptions<Z740Db> o) : base(o) { }
    public DbSet<Z740Parent> Parents => Set<Z740Parent>();
    public DbSet<Z740Kid> Kids => Set<Z740Kid>();
    public DbSet<Z740Holder> Holders => Set<Z740Holder>();
    public DbSet<Z740Box> Boxes => Set<Z740Box>();
    public DbSet<Z740RPoly> RPolys => Set<Z740RPoly>();
    public DbSet<Z740Cat> Cats => Set<Z740Cat>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Z740Parent>().HasMany(p => p.Kids).WithOne().HasForeignKey(k => k.ParentId);
        b.Entity<Z740Parent>().HasMany(p => p.Subs).WithOne().HasForeignKey(p => p.SuperId);
        b.Entity<Z740Kid>().HasMany(k => k.Buddies).WithOne().HasForeignKey(k => k.BuddyOfId);
        b.Entity<Z740Special>();
        b.Entity<Z740Kid>().HasMany(k => k.Boxes).WithOne().HasForeignKey(x => x.KidId);
        b.Entity<Z740Box>().HasMany(x => x.Inner).WithOne().HasForeignKey(x => x.OuterId);
        b.Entity<Z740Holder>().HasMany(h => h.Parents).WithOne().HasForeignKey(p => p.HolderId);
        b.Entity<Z740RPoly>().HasMany(r => r.Cats).WithOne().HasForeignKey(c => c.RPolyId);
        b.Entity<Z740Cat>().HasMany(c => c.Children).WithOne().HasForeignKey(c => c.CatOfId);
        b.Entity<Z740RDerived>();
    }
}

public sealed class Z740ParentProfile : EntitySetProfile<int, Z740Parent>
{
    public Z740ParentProfile(Z740Db db) : base(x => x.Id)
    {
        EntitySetName = "ZParents";
        ExpandEnabled = true;
        MaxExpansionDepth = 6;
        SelectEnabled = true;
        OrderByEnabled = true;
        FilterEnabled = true;
        GetQueryable = () => db.Parents.AsQueryable();
        HasMany(x => x.Kids);
        HasMany(x => x.Subs);
    }
}

public sealed class Z740RPolyProfile : EntitySetProfile<int, Z740RPoly>
{
    public Z740RPolyProfile(Z740Db db) : base(x => x.Id)
    {
        EntitySetName = "RPolys";
        ExpandEnabled = true;
        SelectEnabled = true;
        FilterEnabled = true;
        OrderByEnabled = true;
        GetQueryable = () => db.RPolys.AsQueryable();
        HasMany(x => x.Cats);
    }
}

public sealed class Z740HolderProfile : EntitySetProfile<int, Z740Holder>
{
    public Z740HolderProfile(Z740Db db) : base(x => x.Id)
    {
        EntitySetName = "ZHolders";
        ExpandEnabled = true;
        OrderByEnabled = true;
        FilterEnabled = true;
        GetQueryable = () => db.Holders.AsQueryable();
        HasMany(x => x.Parents);
    }
}

public sealed class Z740KidProfile : EntitySetProfile<int, Z740Kid>
{
    public Z740KidProfile(Z740Db db) : base(x => x.Id)
    {
        EntitySetName = "ZKids";
        ExpandEnabled = true;
        SelectEnabled = true;
        OrderByEnabled = true;
        FilterEnabled = true;
        GetQueryable = () => db.Kids.AsQueryable();
        HasMany(x => x.Buddies);
    }
}

/// <summary>
/// #740 - a self-referential <c>$levels</c> branch beside an expand that reaches a polymorphic target is served
/// through the Include path. The projection path (the same request without the polymorphic sibling) is the
/// oracle: the rows must match it exactly.
/// </summary>
public sealed class Issue740LevelsBesidePolymorphicTests
{
    private static async Task<TestFixture> BuildAsync(SqliteConnection connection)
    {
        TestFixture fx = await TestHostBuilder.BuildAsync(
            b =>
            {
                b.AddEntitySetProfile<Z740ParentProfile>();
                b.AddEntitySetProfile<Z740KidProfile>();
                b.AddEntitySetProfile<Z740HolderProfile>();
                b.AddEntitySetProfile<Z740RPolyProfile>();
            },
            configureServices: s => s.AddDbContext<Z740Db>(o => o.UseSqlite(connection)));

        using IServiceScope scope = fx.App.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Z740Db>();
        db.Database.EnsureCreated();

        // Chain 1 -> 2 -> 3 -> 4 -> 5 through Subs, and a second root, 10.
        db.Holders.Add(new Z740Holder { Id = 1 });
        db.Holders.Add(new Z740Holder { Id = 2 });
        db.SaveChanges();
        db.Parents.Add(new Z740Parent { Id = 1, Tag = "root", HolderId = 1 });
        db.SaveChanges();
        for (int i = 2; i <= 5; i++)
        {
            db.Parents.Add(new Z740Parent { Id = i, SuperId = i - 1, Tag = "L" + (i - 1) });
            db.SaveChanges();
        }

        db.Parents.Add(new Z740Parent { Id = 10, Tag = "root2" });
        db.SaveChanges();

        db.RPolys.Add(new Z740RDerived { Id = 1, Extra = "X" });
        db.SaveChanges();
        db.Cats.Add(new Z740Cat { Id = 1, RPolyId = 1 });
        db.SaveChanges();
        db.Cats.Add(new Z740Cat { Id = 2, CatOfId = 1 });
        db.SaveChanges();
        db.Kids.Add(new Z740Kid { Id = 1, ParentId = 1, Name = "plain" });
        db.Kids.Add(new Z740Special { Id = 2, ParentId = 1, Name = "special", Sparkle = "SP" });
        db.SaveChanges();
        db.Boxes.Add(new Z740Box { Id = 1, KidId = 2 });
        db.SaveChanges();
        db.Boxes.Add(new Z740Box { Id = 2, OuterId = 1 });
        db.SaveChanges();
        db.Kids.Add(new Z740Special { Id = 3, BuddyOfId = 2, Name = "buddy", Sparkle = "B3" });
        db.Kids.Add(new Z740Kid { Id = 4, BuddyOfId = 3, Name = "buddy2" });
        db.SaveChanges();
        return fx;
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(TestFixture fx, string url)
    {
        HttpResponseMessage r = await fx.Client.GetAsync("/odata/" + url);
        return (r.StatusCode, await r.Content.ReadAsStringAsync());
    }

    // The rows with property names sorted, the polymorphic sibling dropped, and OData control information
    // at the envelope ignored, so the two responses compare byte for byte on everything they share.
    private static string Canonical(string body, int kidsDepth = 0)
    {
        JsonElement value = JsonDocument.Parse(body).RootElement.GetProperty("value");
        var sb = new StringBuilder();
        foreach (JsonElement row in value.EnumerateArray())
        {
            Write(sb, row, depth: 0, kidsDepth);
            sb.Append('\n');
        }

        return sb.ToString();
    }

    // Kids is dropped only from objects at kidsDepth (the level whose oracle request cannot carry it).
    private static void Write(StringBuilder sb, JsonElement e, int depth, int kidsDepth)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                foreach (JsonProperty p in e.EnumerateObject()
                             .Where(p => depth != kidsDepth || (p.Name != "Kids" && p.Name != "Kids@odata.count"))
                             .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    sb.Append(p.Name).Append(':');
                    Write(sb, p.Value, depth + 1, kidsDepth);
                    sb.Append(',');
                }

                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                foreach (JsonElement item in e.EnumerateArray())
                {
                    Write(sb, item, depth, kidsDepth);
                    sb.Append(',');
                }

                sb.Append(']');
                break;
            default:
                sb.Append(e.GetRawText());
                break;
        }
    }

    [Theory]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($levels=2)")]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($levels=3)")]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($levels=max)")]
    [InlineData("$filter=Id eq 2", "Kids", "Subs($levels=2)")]
    [InlineData("$top=1", "Kids", "Subs($levels=2)")]
    [InlineData("$filter=Id gt 0", "Kids", "Subs($levels=2)")]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($levels=2;$filter=Tag ne 'L2')")]
    [InlineData("$filter=Id gt 0", "Kids", "Subs($levels=2;$filter=Tag ne 'L2')")]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($levels=3;$filter=Id ne 3)")]
    [InlineData("$filter=Id gt 0", "Kids", "Subs($levels=max;$filter=Tag ne 'L2')")]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($levels=2;$top=1)")]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($levels=3;$orderby=Id desc;$top=1)")]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($levels=2;$select=Tag)")]
    [InlineData("$filter=Id eq 1&$select=Tag", "Kids($select=Name)", "Subs($levels=2)")]
    [InlineData("$filter=Id eq 1", "Kids", "Subs($expand=Subs($levels=2))")]
    public async Task LevelsBesideAPolymorphicExpand_MatchesTheSameRequestWithoutIt(
        string root, string kids, string subs)
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode withStatus, string withBody) = await GetAsync(fx, $"ZParents?{root}&$orderby=Id&$expand={kids},{subs}");
        (HttpStatusCode oracleStatus, string oracleBody) = await GetAsync(fx, $"ZParents?{root}&$orderby=Id&$expand={subs}");

        Assert.True(oracleStatus == HttpStatusCode.OK, "oracle: " + oracleBody);
        Assert.True(withStatus == HttpStatusCode.OK, withBody);
        Assert.Equal(Canonical(oracleBody), Canonical(withBody));
    }

    [Theory]
    [InlineData("$filter=Id eq 1", "Subs($levels=2)")]
    [InlineData("$filter=Id eq 1", "Subs($levels=2;$filter=Id ne 3)")]
    [InlineData("$filter=Id gt 0", "Subs($levels=2;$filter=Tag ne 'L2')")]
    public async Task LevelsBesideAPolymorphicExpandInsideANonPolymorphicLevel_MatchesTheSameRequestWithoutIt(
        string root, string subs)
    {
        // Subs sits BESIDE the polymorphic Kids inside Parents, not under it.
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode withStatus, string withBody) = await GetAsync(
            fx, $"ZHolders?{root}&$orderby=Id&$expand=Parents($expand=Kids,{subs})");
        (HttpStatusCode oracleStatus, string oracleBody) = await GetAsync(
            fx, $"ZHolders?{root}&$orderby=Id&$expand=Parents($expand={subs})");

        Assert.True(oracleStatus == HttpStatusCode.OK, "oracle: " + oracleBody);
        Assert.True(withStatus == HttpStatusCode.OK, withBody);
        Assert.Equal(Canonical(oracleBody, kidsDepth: 1), Canonical(withBody, kidsDepth: 1));
        Assert.Contains("\"Sparkle\":\"SP\"", withBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LevelsBesideAPolymorphicExpand_StillCarriesTheDerivedKid()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode status, string body) = await GetAsync(fx, "ZParents?$filter=Id eq 1&$expand=Kids,Subs($levels=2)");

        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement kids = JsonDocument.Parse(body).RootElement.GetProperty("value")[0].GetProperty("Kids");
        JsonElement special = kids.EnumerateArray().Single(k => k.GetProperty("Id").GetInt32() == 2);
        Assert.Equal("SP", special.GetProperty("Sparkle").GetString());
        Assert.Equal("#OhData.AspNetCore.Tests.Z740Special", special.GetProperty("@odata.type").GetString());
    }

    [Fact]
    public async Task LevelsUnderAPolymorphicTarget_ReachedFromANonPolymorphicRoot_StillAnswers400()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode status, string body) = await GetAsync(
            fx, "ZParents?$filter=Id eq 1&$expand=Kids($expand=Buddies($levels=2))");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("$levels", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LevelsOnANonPolymorphicSelfReference_UnderAPolymorphicRoot_StillAnswers400()
    {
        // The root is polymorphic, so the projection is ineligible for a reason that is not the polymorphic
        // target; the sibling-$levels relaxation must not apply and the #529 refusal stands.
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode status, string body) = await GetAsync(fx, "RPolys?$expand=Cats($expand=Children($levels=2))");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("$levels", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NestedFilterOnAPolymorphicSelfReference_ExcludesTheFilteredRow()
    {
        // Row 4 is also a root of this query and must stay out of kid 3's Buddies.
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode status, string body) = await GetAsync(fx, "ZKids?$orderby=Id&$expand=Buddies($filter=Id ne 4)");

        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement kid3 = JsonDocument.Parse(body).RootElement.GetProperty("value").EnumerateArray()
            .Single(k => k.GetProperty("Id").GetInt32() == 3);
        Assert.Equal(0, kid3.GetProperty("Buddies").GetArrayLength());
    }

    [Fact]
    public async Task ExplicitNestedExpandUnderAPolymorphicTarget_ServesDerivedMembersAtEachLevel()
    {
        // The remedy for a refused $levels under a polymorphic target.
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode status, string body) = await GetAsync(
            fx, "ZParents?$filter=Id eq 1&$expand=Kids($expand=Buddies($expand=Buddies))");

        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement kids = JsonDocument.Parse(body).RootElement.GetProperty("value")[0].GetProperty("Kids");
        JsonElement buddy = kids.EnumerateArray().Single(k => k.GetProperty("Id").GetInt32() == 2)
            .GetProperty("Buddies").EnumerateArray().Single();
        Assert.Equal(3, buddy.GetProperty("Id").GetInt32());
        Assert.Equal("B3", buddy.GetProperty("Sparkle").GetString());
        Assert.Equal("#OhData.AspNetCore.Tests.Z740Special", buddy.GetProperty("@odata.type").GetString());
        Assert.Equal(4, buddy.GetProperty("Buddies").EnumerateArray().Single().GetProperty("Id").GetInt32());
    }

    [Fact]
    public async Task SelectBesideANonPolymorphicExpand_OnAPolymorphicRoot_IsServed()
    {
        // The fallback was taken for the root, so the $select projection is still applied (and declines).
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode status, string body) = await GetAsync(fx, "RPolys?$select=Id&$expand=Cats");

        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement row = JsonDocument.Parse(body).RootElement.GetProperty("value")[0];
        Assert.Equal(1, row.GetProperty("Cats").GetArrayLength());
    }

    [Fact]
    public async Task ComputeInsideAnExpand_BesideAPolymorphicExpand_DoesNotPushDown()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode status, string body) = await GetAsync(
            fx, "ZParents?$filter=Id eq 1&$expand=Kids,Subs($compute=Id add 1 as Next)");

        Assert.True(status != HttpStatusCode.InternalServerError, body);
    }

    [Fact]
    public async Task LevelsOnANonPolymorphicSelfReference_BeneathAPolymorphicNode_StillAnswers400()
    {
        // Inner is not polymorphic, but it lies beneath the polymorphic Kids.
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await BuildAsync(connection);

        (HttpStatusCode status, string body) = await GetAsync(
            fx, "ZParents?$filter=Id eq 1&$expand=Kids($expand=Boxes($expand=Inner($levels=2)))");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("$levels", body, StringComparison.Ordinal);
    }
}
