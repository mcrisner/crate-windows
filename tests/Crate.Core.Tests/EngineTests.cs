using Crate.Core;

namespace Crate.Core.Tests;

/// Real Python, ffmpeg and fpcalc on generated temp files; never a library.
public class EngineTests : TempTest
{
    const string A = "0.4*sin(2*PI*(220+110*floor(mod(t*2,7)))*t)+0.2*sin(2*PI*(660+90*floor(mod(t*3,5)))*t)";
    const string B = "0.4*sin(2*PI*(310+170*floor(mod(t*5,9)))*t)+0.3*sin(2*PI*(1200+230*floor(mod(t*1.3,4)))*t)";
    static readonly Pick pick = new("https://example.com/x", "f", "SoundCloud AAC 160", 160);

    async Task<string> Sound(string name, string expr, int seconds = 70)
    {
        Directory.CreateDirectory(P("src"));
        var p = P(name.Split('/'));
        await ProcessRunner.RunChecked(Paths.Tool("ffmpeg")!, ["-v", "error", "-y", "-f", "lavfi", "-i", $"aevalsrc='{expr}':d={seconds}:s=44100", "-b:a", "128k", p]);
        return p;
    }
    FileReplacer Replacer(string src)
    {
        Directory.CreateDirectory(P("trash"));
        return new()
        {
            StagingRoot = P("staging"), Recycle = p => File.Move(p, P("trash", Path.GetFileName(p))),
            Download = (_, d, _) => { var t = Path.Combine(d, "download" + Path.GetExtension(src)); File.Copy(src, t); return Task.FromResult(t); },
        };
    }
    async Task<string> Old()
    {
        var p = await Sound("lib/A - T é.mp3", A);
        await Tagger.Write(new() { Title = "T é", Artists = ["A"], Album = "Alb", Genre = "House", Source = SourceKind.soundcloud }, "c", null, p);
        return p;
    }

    [EngineFact] public void EverythingIsBundled() => Assert.Empty(Engines.Missing());
    [EngineFact] public async Task PinnedVersionsRun()
    {
        var v = await Engines.Versions();
        foreach (var pin in Engines.Pins) Assert.Contains(pin.Split("==")[1], v);
        Assert.True((await ProcessRunner.Run(Paths.Python, Engines.Spotdl("--version"))).Succeeded);
        Assert.True((await ProcessRunner.Run(Paths.Python, Engines.YtDlp("--version"))).Succeeded);
        var scdl = await ProcessRunner.Run(Paths.Python, Engines.Scdl("--version"));
        Assert.True(scdl.Succeeded, scdl.Combined);
    }
    [EngineFact] public async Task SearchScriptsLoad()
    {
        // Imports only: no network.
        var r = await ProcessRunner.Run(Paths.Python, ["-I", "-X", "utf8", "-c", "import spotapi, soundcloud, spotdl, scdl, yt_dlp, mutagen"]);
        Assert.True(r.Succeeded, r.Combined);
    }
    [EngineFact] public async Task OverlayIsUsedUnderIsolatedPython()
    {
        var o = P("data", "engines", "x");
        Directory.CreateDirectory(o);
        File.WriteAllText(Path.Combine(o, "crate_probe_mod.py"), "v=7\n");
        File.WriteAllText(P("data", "engines", "current.txt"), string.Join(' ', Engines.Pins) + "\n" + o + "\n");
        var r = await ProcessRunner.RunChecked(Paths.Python, ["-I", "-c", "import crate_probe_mod; print(crate_probe_mod.v)"]);
        Assert.Equal("7", r.Stdout.Trim());
    }
    [EngineFact] public async Task ReplaceKeepsTagsAndRecyclesOld()
    {
        var dst = await Replacer(await Sound("src/n.m4a", A)).Replace(await Old(), "", "", pick, true, null);
        Assert.Equal("A - T é.m4a", Path.GetFileName(dst));
        Assert.True(File.Exists(P("trash", "A - T é.mp3")));
        var t = (await Tagger.Read([dst])).Single();
        Assert.Equal(("T é", "Alb", "House"), (t.Title, t.Album, t.Genre));
        Assert.Equal(dst, t.Path);
    }
    [EngineFact] public async Task MismatchRefusedButRedownloadAllowed()
    {
        string o = await Old(), n = await Sound("src/n.m4a", B);
        await Assert.ThrowsAsync<ResolveError>(() => Replacer(n).Replace(o, "", "", pick, true, null));
        Assert.True(File.Exists(o));
        Assert.EndsWith(".m4a", await Replacer(n).Replace(o, "", "", pick, false, null));
    }
    [EngineFact] public async Task BrokenAndPreviewLeaveFile()
    {
        var o = await Old();
        File.WriteAllText(P("j.m4a"), "not audio");
        await Assert.ThrowsAnyAsync<Exception>(() => Replacer(P("j.m4a")).Replace(o, "", "", pick, false, null));
        var p = await Sound("src/p.m4a", A, 20);
        await Assert.ThrowsAsync<ResolveError>(() => Replacer(p).Replace(o, "", "", pick, false, null));
        Assert.True(File.Exists(o));
    }
    [EngineFact] public async Task ScanAndDuplicateByTagsAndFingerprint()
    {
        var o = await Old();
        using var i = new LibraryIndex(P("lib"));
        i.Open(P("i.sqlite"));
        await i.Scan();
        Assert.Equal(1, i.Count);
        i.SetFingerprint(o, await Fingerprint.Compute(o));
        Assert.IsType<DuplicateVerdict.Duplicate>(i.Check(new() { Title = "T e", Artists = ["A"], Duration = 70, SourceURL = "https://x/y" }, 10));
        Assert.NotNull(i.FingerprintMatch(await Fingerprint.Compute(await Sound("src/n.m4a", A)), 70));
        Assert.Null(i.FingerprintMatch(await Fingerprint.Compute(await Sound("src/m.m4a", B)), 70));
    }
    [EngineFact] public async Task OpusBecomesAiff()
    {
        Directory.CreateDirectory(P("src"));
        var s = P("src", "o.opus");
        await ProcessRunner.RunChecked(Paths.Tool("ffmpeg")!, ["-v", "error", "-f", "lavfi", "-i", "sine=d=3", "-c:a", "opus", "-strict", "-2", s]);
        var p = await Audio.Probe(await Audio.FromOpus(s, OpusFallback.aiff, null, _ => { }));
        Assert.Equal(("pcm_s16be", true), (p.Codec, p.IsLossless));
    }
    [EngineFact] public async Task CancelStopsTheWholeTree()
    {
        var h = new ProcessHandle();
        var t = ProcessRunner.Run(Paths.Python, ["-I", "-c", "import subprocess,sys; subprocess.run([sys.executable,'-c','import time; time.sleep(60)'])"], handle: h);
        await Task.Delay(1500);
        h.Pause();
        h.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => t.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}

public class SearchHelperTests : TempTest
{
    const string Reply = "    print('noise'); print('CRATE '+json.dumps({'id':q['id'],'out':{'a':a,'n':n,'pid':os.getpid()}}),flush=True)\n";
    SearchHelper Make(string body, double timeout = 5)
    {
        var p = P($"h{Guid.NewGuid():N}.py");
        File.WriteAllText(p, "import sys,json,os,time\nn=0\nfor line in sys.stdin:\n    q=json.loads(line); a=q['args'][0]; n+=1\n" + body);
        return new(() => p, timeout);
    }

    [EngineFact] public async Task ReusedInOrder()
    {
        var h = Make(Reply);
        var a = await h.Call(["x"]);
        var b = await h.Call(["é \"y\""]);
        Assert.Equal(a.Int("pid"), b.Int("pid"));
        Assert.Equal(("é \"y\"", 2), (b.Str("a"), b.Int("n")));
        h.Stop();
    }
    [EngineFact] public async Task RestartsAfterScriptDies()
    {
        var h = Make("    if a=='die': os._exit(1)\n" + Reply);
        await h.Call(["x"]);
        await Assert.ThrowsAnyAsync<Exception>(() => h.Call(["die"]));
        Assert.Equal(1, (await h.Call(["x"])).Int("n"));
        h.Stop();
    }
    [EngineFact] public async Task TimesOutAndRecovers()
    {
        var h = Make("    if a=='hang': time.sleep(30)\n" + Reply, 2);
        await Assert.ThrowsAnyAsync<Exception>(() => h.Call(["hang"]));
        Assert.Equal("x", (await h.Call(["x"])).Str("a"));
        h.Stop();
    }
    [EngineFact] public async Task CancelledRequestIsSkipped()
    {
        var h = Make("    time.sleep(0.4)\n" + Reply);
        // The first call holds the turn as soon as it is made.
        var a = h.Call(["1"]);
        using var cts = new CancellationTokenSource();
        var b = h.Call(["2"], cts.Token);
        cts.Cancel();
        var c = await h.Call(["3"]);
        await a;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b);
        Assert.Equal(2, c.Int("n"));
        h.Stop();
    }
}
