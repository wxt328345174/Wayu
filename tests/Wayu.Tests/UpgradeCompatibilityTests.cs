using System.IO;
using System.Text.Json;

namespace Wayu.Tests;

public sealed class UpgradeCompatibilityTests
{
    // Minimal synthetic snapshots of the settings used by each generation.
    [Theory]
    [InlineData("0.6.13", """{"DirectSendEnabled":true,"DirectSendKey":66,"SelfVoiceEnabled":true}""",0)]
    [InlineData("0.7.0", """{"TextEnabled":true,"CableVoiceEnabled":false,"VoiceOutputAutoPtt":false,"VoiceOutputPttKey":86}""",0)]
    [InlineData("0.7.3", """{"DictationEnabled":false,"VoiceOutputAutoPtt":true,"VoiceOutputPttKey":86}""",86)]
    [InlineData("0.7.4", """{"VoiceOutputAutoPtt":true,"GameVoiceKey":0,"AudioHostBackground":false}""",0)]
    [InlineData("0.7.5", """{"GameVoiceKey":86,"AudioHostLogin":false,"AudioRouting":null,"LocalSpeechOutput":null}""",86)]
    public void LegacySettingsRemainOptIn(string version,string json,int key)
    {
        var folder=Directory.CreateTempSubdirectory("Wayu-"+version);
        try
        {
            string path=Path.Combine(folder.FullName,"settings.json");
            File.WriteAllText(path,json);
            var o=Options.Load(path);
            Assert.True(o.TextEnabled);
            Assert.False(o.DictationEnabled||o.TeamVoiceEnabled||o.VoiceOutputEnabled);
            Assert.False(o.AudioHostBackground==true||o.AudioHostLogin);
            Assert.Null(o.AudioRouting);
            Assert.Null(o.LocalSpeechOutput);
            Assert.Equal(key,o.GamePttKey);
            string saved=JsonSerializer.Serialize(o);
            foreach(string legacy in new[]{"DirectSendEnabled","DirectSendKey","VoiceOutputAutoPtt","VoiceOutputPttKey"})
                Assert.DoesNotContain(legacy,saved);
        }
        finally{folder.Delete(true);}
    }

    [Fact]
    public void CompareHostWithoutInstallingOrLaunching()
    {
        var source=Directory.CreateTempSubdirectory("Wayu-package");
        try
        {
            string root=Path.Combine(source.FullName,"runtime");
            Assert.Empty(SarIpc.ExpectedExecutable(root,source.FullName));
            foreach(string file in SarIpc.HostFiles)File.WriteAllText(Path.Combine(source.FullName,file),file);
            string old=SarIpc.ExpectedExecutable(root,source.FullName);
            Assert.False(Directory.Exists(root));
            Assert.False(SarHostClient.IsOutdatedExecutable(old,null));
            Assert.False(SarHostClient.IsOutdatedExecutable(old,old.ToUpperInvariant()));
            File.AppendAllText(Path.Combine(source.FullName,SarIpc.HostExe),"updated");
            string current=SarIpc.ExpectedExecutable(root,source.FullName);
            Assert.Equal(Path.Combine(SarIpc.RuntimeDirectory(root,source.FullName),SarIpc.HostExe),current);
            bool outdated=SarHostClient.IsOutdatedExecutable(old,current);
            Assert.True(outdated);
            var result=SelfTestEnvironment.UpgradeRequired(SelfTestStepId.Tx,outdated);
            Assert.Equal(SelfTestAction.RestartAudioHost,result!.ActionKind);
            Assert.Null(SelfTestEnvironment.UpgradeRequired(SelfTestStepId.Rx,outdated));
            Assert.Null(SelfTestEnvironment.UpgradeRequired(SelfTestStepId.Tx,false));
        }
        finally{source.Delete(true);}
    }

    [Fact]
    public async Task JapaneseLocalVoiceRequiresModelsBeforeSynthesis()
    {
        var o=new Options{JapanMode=true,DictationEnabled=true,VoiceOutputEnabled=true,VoiceOutputBackend="local"};
        var env=new SelfTestEnvironment(o,AudioSelections.Resolve(o,[]),null!,null!,null!,null!,null!,null,null!,null,null!,null!,default);
        var result=await env.CheckAsync(SelfTestStepId.Tts,false,default);
        Assert.Equal(SelfTestAction.GoModels,result.ActionKind);
        Assert.Equal(VoiceOutputCheck.UnsupportedBackendMessage(o),result.Message);
    }
}

public partial class WindowsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task StartWithoutVoiceDoesNotCommitAudioRoute(bool copyOnly)=>ui.RunAsync(_=>
    {
        var o=new Options{TextEnabled=!copyOnly,DictationEnabled=copyOnly,Microphone="mic",AutoCheckUpdates=false};
        var vault=new MemoryVault();
        vault.Values[ModelStore.LegacyTarget]="mock";
        var saves=new List<Options>();
        var w=new MainWindow(o,v=>saves.Add(v with{}),vault,()=>[new("mic","测试麦")],
            supportFiles:syntheticSupport,listPlaybackDevices:()=>[new("ear","测试耳机",IsDefault:true)])
        {
            PrepareSession=_=>new(),
            RunSession=(_,_,ct)=>Task.Delay(Timeout.Infinite,ct),
            CaptionKeyHeld=_=>false
        };
        UseOfflineProbes(w);
        try
        {
            w.ToggleTranslation();
            WaitUntilStarted(w);
            Assert.False(w.HasPendingSarChanges);
            Assert.All(saves.Append(o),v=>{Assert.Null(v.AudioRouting);Assert.Null(v.LocalSpeechOutput);});
        }
        finally
        {
            if(Equals(w.StartButton.Content,"暂停翻译"))StopSession(w);
            w.Close();
        }
    },20);
}
