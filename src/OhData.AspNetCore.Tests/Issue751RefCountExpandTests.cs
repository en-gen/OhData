using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OhData;
using Xunit;

namespace OhData.AspNetCore.Tests;

// #751: $expand=Nav/$ref and $expand=Nav/$count were dropped under a 200 (the navigation absent from
// every row). They are refused with 501 before any handler runs, on every read route.
public sealed class Issue751RefCountExpandTests
{
    public sealed class N751Order
    {
        public int Id { get; set; }
        public List<N751Line> Lines { get; set; } = new();
    }

    public sealed class N751Account
    {
        public int Id { get; set; }
        public List<N751Line> Lines { get; set; } = new();
        public List<N751Line> Secrets { get; set; } = new();
    }

    public sealed class N751Line
    {
        public int Id { get; set; }
    }

    public sealed class N751Node
    {
        public int Id { get; set; }
        public List<N751Node> Children { get; set; } = new();
    }

    private static readonly N751Order[] Store = { new() { Id = 1 }, new() { Id = 2 } };
    private static int s_delegateCalls;
    private static int s_handlerCalls;

    private static Task<ILookup<int, N751Line>> Lines(IReadOnlyCollection<int> keys, CancellationToken ct)
    {
        Interlocked.Increment(ref s_delegateCalls);
        return Task.FromResult(keys.Select(k => new { Key = k, Line = new N751Line { Id = k } })
            .ToLookup(x => x.Key, x => x.Line));
    }

    public sealed class QueryableProfile : EntitySetProfile<int, N751Order>
    {
        public QueryableProfile() : base(x => x.Id)
        {
            EntitySetName = "N751Queryables";
            ExpandEnabled = true;
            HasMany<N751Line>(x => x.Lines, batchGetAll: (keys, ct) => Lines(keys, ct));
            GetQueryable = () => Store.AsQueryable();
            GetById = (id, ct) => OhDataResult.Success<N751Order?>(Store.FirstOrDefault(o => o.Id == id));
        }
    }

    public sealed class GetAllProfile : EntitySetProfile<int, N751Order>
    {
        public GetAllProfile() : base(x => x.Id)
        {
            EntitySetName = "N751GetAlls";
            ExpandEnabled = true;
            HasMany<N751Line>(x => x.Lines, batchGetAll: (keys, ct) => Lines(keys, ct));
            GetAll = ct => OhDataResult.Success<IEnumerable<N751Order>>(Store);
            GetById = (id, ct) => OhDataResult.Success<N751Order?>(Store.FirstOrDefault(o => o.Id == id));
        }
    }

    public sealed class NodeProfile : EntitySetProfile<int, N751Node>
    {
        public NodeProfile() : base(x => x.Id)
        {
            EntitySetName = "N751Nodes";
            ExpandEnabled = true;
            HasMany<N751Node>(
                x => x.Children,
                batchGetAll: (keys, ct) =>
                {
                    Interlocked.Increment(ref s_delegateCalls);
                    return Task.FromResult(keys.Select(k => new N751Node { Id = k + 100 }).ToLookup(n => n.Id - 100));
                });
            GetQueryable = () => new[] { new N751Node { Id = 1 } }.AsQueryable();
        }
    }

    public sealed class PriorityOneProfile : ODataEntitySetProfile<int, N751Order>
    {
        public PriorityOneProfile() : base(x => x.Id)
        {
            EntitySetName = "N751P1s";
            ExpandEnabled = true;
            HasMany(x => x.Lines);
            GetODataQueryable = (options, _) =>
            {
                Interlocked.Increment(ref s_handlerCalls);
                return Task.FromResult(new ODataQueryResult<N751Order> { Items = Store.AsQueryable() });
            };
        }
    }

    public sealed class FlagOffProfile : EntitySetProfile<int, N751Order>
    {
        public FlagOffProfile() : base(x => x.Id)
        {
            EntitySetName = "N751FlagOffs";
            ExpandEnabled = false;
            HasMany<N751Line>(x => x.Lines, batchGetAll: (keys, ct) => Lines(keys, ct));
            GetQueryable = () => Store.AsQueryable();
        }
    }

    public sealed class AllowlistProfile : EntitySetProfile<int, N751Account>
    {
        public AllowlistProfile() : base(x => x.Id)
        {
            EntitySetName = "N751Allowlists";
            ExpandEnabled = true;
            ExpandProperties(x => x.Lines);
            HasMany<N751Line>(x => x.Lines, batchGetAll: (keys, ct) => Lines(keys, ct));
            HasMany<N751Line>(x => x.Secrets, batchGetAll: (keys, ct) => Lines(keys, ct));
            GetQueryable = () => new[] { new N751Account { Id = 1 } }.AsQueryable();
        }
    }

    private static Task<TestFixture> HostAsync()
    {
        Interlocked.Exchange(ref s_delegateCalls, 0);
        Interlocked.Exchange(ref s_handlerCalls, 0);
        return TestHostBuilder.BuildAsync(b =>
        {
            b.AddEntitySetProfile<QueryableProfile>();
            b.AddEntitySetProfile<GetAllProfile>();
            b.AddEntitySetProfile<NodeProfile>();
            b.AddEntitySetProfile<PriorityOneProfile>();
            b.AddEntitySetProfile<FlagOffProfile>();
            b.AddEntitySetProfile<AllowlistProfile>();
        });
    }

    private static async Task<(HttpStatusCode Status, string Body)> GetAsync(TestFixture fx, string url)
    {
        HttpResponseMessage res = await fx.Client.GetAsync(url);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private static string ErrorCode(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetString()!;

    [Theory]
    [InlineData("/odata/N751Queryables?$expand=Lines/$ref", "$ref")]
    [InlineData("/odata/N751Queryables?$expand=Lines/$count", "$count")]
    [InlineData("/odata/N751Queryables(1)?$expand=Lines/$ref", "$ref")]
    [InlineData("/odata/N751Queryables(1)?$expand=Lines/$count", "$count")]
    [InlineData("/odata/N751GetAlls?$expand=Lines/$ref", "$ref")]
    [InlineData("/odata/N751GetAlls?$expand=Lines/$count", "$count")]
    [InlineData("/odata/N751GetAlls(1)?$expand=Lines/$ref", "$ref")]
    [InlineData("/odata/N751GetAlls(1)?$expand=Lines/$count", "$count")]
    public async Task ARefOrCountExpand_Is501_AndNoDelegateRuns(string url, string option)
    {
        TestFixture fx = await HostAsync();

        (HttpStatusCode status, string body) = await GetAsync(fx, url);

        Assert.Equal(HttpStatusCode.NotImplemented, status);
        Assert.Contains("UnsupportedQueryOption", body, StringComparison.Ordinal);
        Assert.Contains(option, body, StringComparison.Ordinal);
        Assert.Contains("Lines", body, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref s_delegateCalls));
        Assert.Equal(0, Volatile.Read(ref s_handlerCalls));
    }

    [Theory]
    [InlineData("/odata/N751Nodes?$expand=Children($expand=Children/$ref)", "$ref")]
    [InlineData("/odata/N751Nodes?$expand=Children($expand=Children/$count)", "$count")]
    public async Task ARefOrCountExpand_NestedUnderANavigation_Is501(string url, string option)
    {
        TestFixture fx = await HostAsync();

        (HttpStatusCode status, string body) = await GetAsync(fx, url);

        Assert.Equal(HttpStatusCode.NotImplemented, status);
        Assert.Contains(option, body, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref s_delegateCalls));
    }

    [Theory]
    [InlineData("/odata/N751Queryables?$expand=Lines/$ref($search=zzz)")]
    [InlineData("/odata/N751Queryables(1)?$expand=Lines/$ref($search=zzz)")]
    public async Task ARefExpandCarryingANestedSearch_Is501_AndNoDelegateRuns(string url)
    {
        TestFixture fx = await HostAsync();

        (HttpStatusCode status, string body) = await GetAsync(fx, url);

        Assert.Equal(HttpStatusCode.NotImplemented, status);
        Assert.Contains("UnsupportedQueryOption", body, StringComparison.Ordinal);
        Assert.Equal(0, Volatile.Read(ref s_delegateCalls));
    }

    [Fact]
    public async Task ARefExpand_OnAPriorityOneRoute_Is501_AndTheProfileHandlerIsNotReached()
    {
        TestFixture fx = await HostAsync();

        (HttpStatusCode status, _) = await GetAsync(fx, "/odata/N751P1s?$expand=Lines/$ref");

        Assert.Equal(HttpStatusCode.NotImplemented, status);
        Assert.Equal(0, Volatile.Read(ref s_handlerCalls));
    }

    [Theory]
    [InlineData("/odata/N751Queryables?$expand=Lines")]
    [InlineData("/odata/N751Queryables(1)?$expand=Lines")]
    [InlineData("/odata/N751GetAlls?$expand=Lines")]
    public async Task APlainExpand_StillAnswers200_AndReachesTheDelegate(string url)
    {
        TestFixture fx = await HostAsync();

        (HttpStatusCode status, string body) = await GetAsync(fx, url);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Lines", body, StringComparison.Ordinal);
        Assert.True(Volatile.Read(ref s_delegateCalls) > 0);
    }

    [Theory]
    [InlineData("/odata/N751FlagOffs?$expand=Lines/$ref", "/odata/N751FlagOffs?$expand=Lines")]
    [InlineData("/odata/N751FlagOffs?$expand=Lines/$count", "/odata/N751FlagOffs?$expand=Lines")]
    public async Task ADisabledExpand_IsRefusedTheSameWayWithRefOrCount(string refUrl, string plainUrl)
    {
        TestFixture fx = await HostAsync();

        (HttpStatusCode plainStatus, string plainBody) = await GetAsync(fx, plainUrl);
        (HttpStatusCode refStatus, string refBody) = await GetAsync(fx, refUrl);

        Assert.NotEqual(HttpStatusCode.OK, plainStatus);
        Assert.Equal(plainStatus, refStatus);
        Assert.Equal(ErrorCode(plainBody), ErrorCode(refBody));
        Assert.Equal(0, Volatile.Read(ref s_delegateCalls));
    }

    // MS's SelectExpand validator never visits a $ref/$count item, so an ExpandProperties allowlist
    // does not refuse it (the plain form is 400); the gate's 501 is what stops it.
    [Theory]
    [InlineData("/odata/N751Allowlists?$expand=Secrets/$ref")]
    [InlineData("/odata/N751Allowlists?$expand=Secrets/$count")]
    public async Task ADisallowedNavigation_WithRefOrCount_IsRefused_NeverServed(string url)
    {
        TestFixture fx = await HostAsync();

        (HttpStatusCode plainStatus, _) = await GetAsync(fx, "/odata/N751Allowlists?$expand=Secrets");
        (HttpStatusCode status, string body) = await GetAsync(fx, url);

        Assert.Equal(HttpStatusCode.BadRequest, plainStatus);
        Assert.Equal(HttpStatusCode.NotImplemented, status);
        Assert.Equal("UnsupportedQueryOption", ErrorCode(body));
        Assert.Equal(0, Volatile.Read(ref s_delegateCalls));
    }

    [Theory]
    [InlineData("/odata/P529Things?$expand=Children/$ref")]
    [InlineData("/odata/P529Things?$expand=Children/$count")]
    [InlineData("/odata/P529Things(1)?$expand=Children/$ref")]
    public async Task OnEfSqlite_ARefOrCountExpand_Is501_NotAnAbsentNavigationUnder200(string url)
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using TestFixture fx = await TestHostBuilder.BuildAsync(
            b => b.AddEntitySetProfile<P529BaseProfile>(),
            configureServices: services => services.AddDbContext<P529DbContext>(o => o.UseSqlite(connection)));
        using (IServiceScope scope = fx.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<P529DbContext>();
            db.Database.EnsureCreated();
            db.Things.Add(new P529Base { Id = 1, Name = "base" });
            db.Children.Add(new P529Child { Id = 10, BaseId = 1, Body = "c1" });
            db.Children.Add(new P529Child { Id = 11, BaseId = 1, Body = "c2" });
            db.SaveChanges();
        }

        (HttpStatusCode status, string body) = await GetAsync(fx, url);

        Assert.Equal(HttpStatusCode.NotImplemented, status);
        Assert.Contains("UnsupportedQueryOption", body, StringComparison.Ordinal);
    }
}
