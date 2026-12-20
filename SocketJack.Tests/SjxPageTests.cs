#nullable enable
using System.Net;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Hosting;

namespace SocketJack.Tests;

[TestClass]
public sealed class SjxPageTests
{
    private const string Page = "/profile.sjx";
    private static bool Admin(string name) => name == "operator";
    private static SjxIdentity? Account(string who, string route) =>
        who == "" ? SjxIdentity.Anonymous : new SjxIdentity(who, "member-v1");

    [TestMethod]
    public async Task TemplatesExecuteOnlySelectedHandlersOnceAndEncodeResults()
    {
        var pages = new SjxPages(Admin, Account);
        int calls = 0;
        const string value = "<img src='x' onerror=\"example\"> & {{NoEval}}";
        pages.Register("Name", (c,_) => {
            Assert.AreEqual(Page, c.Route);
            Assert.AreEqual("request",c.Credential);
            Assert.AreEqual("v1",c.DataRevision);
            calls++;
            return Task.FromResult<string?>(value);
        });
        pages.Register("False", (_,_) => Task.FromResult<string?>("false"));
        pages.Register("Never", (_,_) => throw new Exception("Unselected branch executed."));
        const string literal = "<script>if (ok) { f({x:1}); }</script>";
        pages.ReplaceSource("operator",Page,literal + @"\{{Name}} {{#if Name}}{{#if False}}{{Never}}{{else}}{{Name}} {{Name}}{{/if}}{{else}}{{Never}}{{/if}}");
        var expected = WebUtility.HtmlEncode(value);
        Assert.AreEqual(literal + "{{Name}} " + expected + " " + expected,await pages.RenderAsync("request",Page,"v1"));
        Assert.AreEqual(1,calls);
    }

    [TestMethod]
    public async Task RequireAdministratorAndOptimisticRevisionForEverySourceChange()
    {
        var pages = new SjxPages(Admin, Account);
        Assert.ThrowsException<UnauthorizedAccessException>(()=>pages.ReadSource("guest", Page));
        Assert.ThrowsException<UnauthorizedAccessException>(()=>pages.ReplaceSource("guest", Page, "write"));
        Assert.ThrowsException<UnauthorizedAccessException>(()=>pages.ValidateSource("guest", "{{unknown}}"));
        Assert.ThrowsException<ArgumentException>(()=>pages.ReplaceSource("operator","/../profile.sjx","bad route"));
        pages.Register("Flag", (_,_)=>Task.FromResult<string?>("0"));
        var revision = pages.ReplaceSource("operator",Page,"original");
        foreach(var invalid in new[]{"{{missing}}","{{Flag.GetType()}}","{{Flag()}}","{{{Flag}}}","{{else}}","{{/if}}",
                    "{{#if Flag}}","{{#if Flag}}{{else}}{{else}}{{/if}}","{{Flag",string.Concat(Enumerable.Repeat("{{#if Flag}}",33))})
            Assert.ThrowsException<FormatException>(()=>pages.ReplaceSource("operator",Page,invalid,revision));
        Assert.ThrowsException<InvalidOperationException>(()=>pages.ReplaceSource("operator",Page,"blind"));
        Assert.AreEqual("original",pages.ReadSource("operator",Page).Source);
        Assert.AreEqual("original",await pages.RenderAsync("person",Page,"1"));
        var next = pages.ReplaceSource("operator",Page,"replacement",revision);
        Assert.AreNotEqual(revision,next);
        Assert.ThrowsException<InvalidOperationException>(()=>pages.ReplaceSource("operator",Page,"stale",revision));
        Assert.AreEqual("replacement",await pages.RenderAsync("person",Page,"1"));
    }

    [TestMethod]
    public async Task CachePartitionsAndEvictionsAreIndependent()
    {
        string scope="read";
        bool allowed=true;
        var pages = new SjxPages(Admin,(handle,_)=>!allowed?null:
            handle.Length==0?SjxIdentity.Anonymous:new SjxIdentity(handle.Split('/')[0],scope));
        int calls=0;
        pages.Register("Value",(_,_)=>Task.FromResult<string?>((++calls).ToString()));
        foreach(var route in new[]{Page,"/b"}) pages.ReplaceSource("operator",route,"{{Value}}");
        Task<string> Get(string who,string route=Page,string version="1") => pages.RenderAsync(who,route,version);
        Assert.AreEqual("1",await Get("a/one"));
        Assert.AreEqual("1",await Get("a/two"));
        Assert.AreEqual("2",await Get("b"));
        Assert.AreEqual("3",await Get("a","/b"));
        pages.InvalidateUser("b");
        Assert.AreEqual("1",await Get("a"));
        Assert.AreEqual("4",await Get("b"));
        pages.InvalidateRoute("/b");
        Assert.AreEqual("5",await Get("a","/b"));
        Assert.AreEqual("1",await Get("a"));
        Assert.AreEqual("6",await Get("a",version:"2"));
        scope="write";
        Assert.AreEqual("7",await Get("a",version:"2"));
        allowed=false;
        await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(()=>Get("a",version:"2"));
        allowed=true;
        Assert.AreNotEqual(await Get(""),await Get(""));
        Assert.AreNotEqual(await Get("a",version:""),await Get("a",version:""));
        pages.ClearCache();
        Assert.AreNotEqual("7",await Get("a",version:"2"));
    }

    [TestMethod]
    public async Task AuthorizationChangesAndInvalidationRejectInFlightOutput()
    {
        foreach(var change in new[]{"scope","revoke","user","route","source","clear","cancel"})
        {
            var block = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            SjxIdentity? identity=new SjxIdentity("a","v1");
            var pages=new SjxPages(Admin,(_,_)=>identity);
            pages.Register("Wait",(_,_)=>block.Task);
            var revision=pages.ReplaceSource("operator",Page,"{{Wait}}");
            using var source=new CancellationTokenSource();
            var request=pages.RenderAsync("context",Page,"a",source.Token);
            switch(change) {
                case "scope": identity=new SjxIdentity("a","v2");break;
                case "revoke": identity=null;break;
                case "source": pages.ReplaceSource("operator",Page,"updated",revision);break;
                case "user": pages.InvalidateUser("a");break;
                case "route": pages.InvalidateRoute(Page);break;
                case "cancel": source.Cancel();break;
                default: pages.ClearCache();break;
            }
            block.SetResult("stale");
            if(change is "scope" or "revoke")await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(()=>request);
            else if(change=="cancel")await Assert.ThrowsExceptionAsync<OperationCanceledException>(()=>request);
            else await Assert.ThrowsExceptionAsync<InvalidOperationException>(()=>request);
        }
    }

    [TestMethod]
    public async Task FailedExpiredAndOversizePagesAreNotHits()
    {
        int calls=0;
        var pages=new SjxPages(Admin,Account,TimeSpan.FromMilliseconds(20),maxCacheBytes:1024);
        pages.Register("Value",(_,_)=> ++calls==1?throw new InvalidOperationException():Task.FromResult<string?>(calls.ToString()));
        pages.ReplaceSource("operator",Page,"{{Value}}");
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(()=>pages.RenderAsync("a",Page,"1"));
        Assert.AreEqual("2",await pages.RenderAsync("a",Page,"1"));
        await Task.Delay(60);
        Assert.AreEqual("3",await pages.RenderAsync("a",Page,"1"));
        pages.ReplaceSource("operator","/large",new string('x',600)+"{{Value}}");
        Assert.AreNotEqual(await pages.RenderAsync("a","/large","1"),await pages.RenderAsync("a","/large","1"));
    }

    [TestMethod]
    public async Task EncryptedDatabaseRestoresOnlyAuthorizedCurrentOutput()
    {
        var path=Path.Combine(Path.GetTempPath(),"sjx-fixture-"+Guid.NewGuid().ToString("N"),"pages.json");
        int calls=0;
        string scope="one";
        bool allowed=true;
        SjxPages Open(SjxDatabaseCache db, string prefix="",TimeSpan? ttl=null) {
            var pages=new SjxPages(Admin,(who,_)=>allowed?new SjxIdentity(who,scope):null,cacheLifetime:ttl,database:db);
            pages.Register("Value",(_,_)=>Task.FromResult<string?>("fixture-marker-"+(++calls)));
            pages.ReplaceSource("operator",Page,prefix+"{{Value}}");
            return pages;
        }
        using(var db=new SjxDatabaseCache(path))
            Assert.AreEqual("fixture-marker-1",await Open(db).RenderAsync("A",Page,"1"));
        Assert.IsFalse(Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains("fixture-marker"));
        using(var db=new SjxDatabaseCache(path)) {
            var pages=Open(db);
            allowed=false;
            await Assert.ThrowsExceptionAsync<UnauthorizedAccessException>(()=>pages.RenderAsync("A",Page,"1"));
            allowed=true;
            Assert.AreEqual("fixture-marker-1",await pages.RenderAsync("A",Page,"1"));
            Assert.AreEqual("fixture-marker-2",await pages.RenderAsync("B",Page,"1"));
            pages.InvalidateUser("A");
        }
        using(var db=new SjxDatabaseCache(path)) {
            var pages=Open(db);
            Assert.AreEqual("fixture-marker-3",await pages.RenderAsync("A",Page,"1"));
            Assert.AreEqual("fixture-marker-2",await pages.RenderAsync("B",Page,"1"));
            scope="two";
            Assert.AreEqual("fixture-marker-4",await pages.RenderAsync("A",Page,"1"));
            Assert.AreEqual("fixture-marker-5",await pages.RenderAsync("A",Page,"2"));
        }
        using(var db=new SjxDatabaseCache(path))
            Assert.AreEqual("new fixture-marker-6",await Open(db,"new ").RenderAsync("A",Page,"2"));
        using(var db=new SjxDatabaseCache(path))
            Assert.AreEqual("new fixture-marker-7",await Open(db,"new ",TimeSpan.Zero).RenderAsync("A",Page,"2"));
    }
}
