using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SocketJack.Hosting;
using SocketJack.Diagnostics;

namespace SocketJack.Tests;

[TestClass]
public sealed class ReleaseBranchTests {
    private readonly string root = Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
    private ReleaseBranch Open() => new(root,"example","release",name=>name=="admin");
    private static Dictionary<string,byte[]> Snapshot(string value) => new() { ["src/App.cs"]=Encoding.UTF8.GetBytes(value) };
    private sealed class Broker : IPublishingAuthority {
        public long Active;
        public bool TryActivate(string site,string branch,long revision,string digest,string id,string user) {
            if(site!="example"||branch!="release"||digest.Length!=64||user!="admin"||id!="built")return false;
            Active=revision;return true;
        }
    }
    private static Task<BuildCandidate> Success(SourceRevision snapshot, CancellationToken _) =>
        Task.FromResult(new BuildCandidate { Compiled=true, TestsPassed=true, ReleaseId="built" });

    [TestMethod]
    public async Task OnlyAnApprovedErrorFreeRevisionActivates() {
        var branch=Open();var broker=new Broker();
        Assert.ThrowsException<UnauthorizedAccessException>(()=>branch.Commit("user",0,"Denied",Snapshot("a")));
        Assert.AreEqual(1L,branch.Commit("admin",0,"First",Snapshot("a")));
        Assert.AreEqual(1L,branch.Commit("admin",1,"Duplicate",Snapshot("a")));
        Assert.ThrowsException<InvalidOperationException>(()=>branch.Commit("admin",0,"Stale",Snapshot("b")));
        Assert.AreEqual("active",(await branch.BuildAsync(1,Success,broker)).State);
        branch.Commit("admin",1,"Compile error",Snapshot("b"));
        var failed=await branch.BuildAsync(2,(_,_)=>Task.FromResult(new BuildCandidate{Compiled=true,TestsPassed=true,ReleaseId="built",
            Diagnostics=new[]{new BuildDiagnostic{Code="CS1002",Line=5}}}),broker);
        Assert.AreEqual("failed",failed.State);
        Assert.AreEqual("CS1002",Open().Status().Diagnostics.Single().Code);
        branch.Commit("admin",2,"Missing test result",Snapshot("c"));
        Assert.AreEqual("failed",(await branch.BuildAsync(3,(_,_)=>Task.FromResult(new BuildCandidate{Compiled=true,ReleaseId="built"}),broker)).State);
        Assert.AreEqual(1L,broker.Active);
        Assert.AreEqual("active",Open().Status(1).State);
        Assert.AreEqual("a",Encoding.UTF8.GetString(Open().Read(1).Files.Single().Value));
    }
    [TestMethod]
    public async Task ChangedHeadAndRoleRevocationPreventActivation() {
        bool approved=true;
        var branch=new ReleaseBranch(root,"example","release",n=>approved && n=="admin");
        var broker=new Broker();
        branch.Commit("admin",0,"One",Snapshot("1"));
        var result=await branch.BuildAsync(1,(s,t)=>{
            branch.Commit("admin",1,"Newer",Snapshot("2"));
            return Success(s,t);
        },broker);
        Assert.AreEqual("superseded",result.State);
        result=await branch.BuildAsync(2,(s,t)=>{approved=false;return Success(s,t);},broker);
        Assert.AreEqual("failed",result.State);
        Assert.AreEqual(0L,broker.Active);
    }
    [TestMethod]
    public void PathAliasesAndCorruptSnapshotsAreRejected() {
        foreach (var path in new[]{"../outside","CON.txt","a:b","a//b","x\\data","foo/.git/config","e. ","."})
            Assert.ThrowsException<ArgumentException>(()=>ReleaseBranch.ValidatePath(path));
        var branch=Open();
        Assert.ThrowsException<ArgumentException>(()=>branch.Commit("admin",0,"Conflict",new Dictionary<string,byte[]> {
            ["App.cs"]=new byte[1],["app.cs"]=new byte[1]}));
        branch.Commit("admin",0,"Test",Snapshot("a"));
        var pathToSnapshot=Directory.GetFiles(root,"*.source",SearchOption.AllDirectories).Single();
        File.WriteAllText(pathToSnapshot,File.ReadAllText(pathToSnapshot).Replace("YQ==","Yg=="));
        Assert.ThrowsException<InvalidDataException>(()=>branch.Read());
    }
}
