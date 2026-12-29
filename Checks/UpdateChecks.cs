using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using ZapretUI.Services;

internal static class UpdateChecks
{
    internal static async Task Run(Action<bool,string> check, string[] args)
    {
        var current=new Version(1,0,0);
        check(GitHubUpdates.Label(current)=="1.0" && GitHubUpdates.Label(new(1,0,1))=="1.0.1","display version");
        using var key=new ECDsaCng(256);
        var pub=Convert.ToBase64String(key.Key.Export(CngKeyBlobFormat.EccPublicBlob));
        byte[] file={1,2,3};
        var r=new AppRelease("1.1.0",3,Convert.ToHexString(SHA256.HashData(file)),"Новое\n• Тест");
        byte[] data=JsonSerializer.SerializeToUtf8Bytes(r);
        var signature=key.SignData(data,HashAlgorithmName.SHA256);
        byte[] Pack()=>JsonSerializer.SerializeToUtf8Bytes(new {Data=data,Signature=signature});
        check(GitHubUpdates.Verify(Pack(),current,pub)==r,"signed notes");
        check(GitHubUpdates.Verify(Pack(),new(1,1,0),pub)==null,"same release");
        check(GitHubUpdates.Verify(Pack(),new(1,2,0),pub)==null,"older release");
        var latest = new Version(1,0,45);
        var previous = ReleaseHistory.Previous("1.0.45|1.0.3.0", latest);
        check(previous == new Version(1,0,3), "installer normalizes file version");
        check(ReleaseHistory.Previous("1.0.4|1.0.3.0", latest)==null &&
            ReleaseHistory.Previous("1.0.45|1.0.45.0", latest)==null &&
            ReleaseHistory.Previous("1.0.45|", latest)==null, "ignore stale, same and fresh install markers");
        var upgrade = r with {Version="1.0.45", History=new()
        {
            ["1.0.45"]="новое\n\nEnglish\nlatest", ["1.0.3"]="old", ["1.0.4"]="пропущено\n\nEnglish\nmissed",
            ["1.0.100"]="future", ["bad"]="ignored"
        }};
        var payload=JsonSerializer.SerializeToUtf8Bytes(upgrade);
        var signedHistory=JsonSerializer.SerializeToUtf8Bytes(new {Data=payload,Signature=key.SignData(payload,HashAlgorithmName.SHA256)});
        var found=GitHubUpdates.Verify(signedHistory,previous!,pub)!;
        check(ReleaseHistory.Available(found,previous!,false)=="новое\n\nZapretUI 1.0.4\n\nпропущено","upgrade across 1.0.4");
        check(ReleaseHistory.Available(found,new(1,0,4),true)=="latest","direct upgrade");
        check(ReleaseHistory.Format(found.History!,null,latest,false)=="новое","fresh install");
        check(ReleaseHistory.Available(r,current,false)==r.Notes,"old signed manifest");
        check(GitHubUpdates.Verify(signedHistory,latest,pub)==null,"no repeated update");
        var legacy = r with { Notes="Раздел\r\n\r\n• Текст\r\nEnglish \r\nSection\r\n\r\n• Text\r\n\r\nРанее · Earlier versions\r\nmixed" };
        check(ReleaseHistory.Available(legacy,current,false)=="Раздел\n• Текст","legacy RU only");
        check(ReleaseHistory.Available(legacy,current,true)=="Section\n• Text","legacy EN only");
        check(ReleaseHistory.Available(legacy with {History=new()},current,true)=="Section\n• Text","empty history fallback");
        check(ReleaseHistory.Available(found,previous!,true)=="latest\n\nZapretUI 1.0.4\n\nmissed","all skipped EN only");
        var five = new Version(1,0,5);
        check(ReleaseHistory.Previous("1.0.5|1.0.45.0",five)==latest,"45 precedes 5");
        check(ReleaseHistory.Previous("1.0.45|1.0.5.0",latest)==null,"5 never downgrades to 45");
        check(GitHubUpdates.Verify(signedHistory,five,pub)==null,"live 45 not offered after 5");
        var next = new Version(1,0,55);
        var update = r with {Version="1.0.55",History=new() {
            ["1.0.55"]="current",["1.0.5"]="five",["1.0.45"]="prior",["1.0.4"]="four" }};
        var bytes=JsonSerializer.SerializeToUtf8Bytes(update);
        var manifest=JsonSerializer.SerializeToUtf8Bytes(new {Data=bytes,Signature=key.SignData(bytes,HashAlgorithmName.SHA256)});
        foreach (var old in new[]{latest,five})
            check(GitHubUpdates.Verify(manifest,old,pub)?.Version=="1.0.55","direct upgrade from "+old);
        check(GitHubUpdates.Verify(manifest,next,pub)==null,"no repeat update");
        check(GitHubUpdates.Verify(manifest,new(1,0,56),pub)==null,"no downgrade");
        check(ReleaseHistory.Available(update,five,false)=="current","5 to 55");
        check(ReleaseHistory.Available(update,latest,false)=="current\n\nZapretUI 1.0.5\n\nfive","45 to 55");
        check(GitHubUpdates.Compare(new(1,0,4),latest)<0 && GitHubUpdates.Compare(latest,five)<0,"public order 4 < 45 < 5");
        check(GitHubUpdates.Label(next)=="1.0.55" && GitHubUpdates.Compare(new(1,0,56),next)>0,"direct numbering");
        var sixty = new Version(1,0,60);
        var currentRelease = update with {Version="1.0.60",History=new(){["1.0.60"]="new",["1.0.55"]="previous"}};
        var sixtyBytes = JsonSerializer.SerializeToUtf8Bytes(currentRelease);
        var sixtyManifest = JsonSerializer.SerializeToUtf8Bytes(new {Data=sixtyBytes, Signature=key.SignData(sixtyBytes,HashAlgorithmName.SHA256)});
        check(GitHubUpdates.Verify(sixtyManifest,next,pub)?.Version=="1.0.60","55 to 60");
        check(GitHubUpdates.Verify(sixtyManifest,sixty,pub)==null,"60 no loop");
        check(ReleaseHistory.Available(currentRelease,next,false)=="new","55 to 60 history");
        var oneTen = new Version(1,1,0);
        check(GitHubUpdates.Label(oneTen)=="1.1.0" && GitHubUpdates.Label(new(1,1,0,0))=="1.1.0","keep zero patch in version label");
        foreach (var old in new[]{latest,five,next,sixty})
        {
            check(GitHubUpdates.Verify(Pack(),old,pub)?.Version=="1.1.0","direct upgrade to 1.1.0 from "+old);
            check(ReleaseHistory.Previous("1.1.0|"+old+".0",oneTen)==old,"read upgrade marker from "+old);
        }
        check(GitHubUpdates.Verify(sixtyManifest,oneTen,pub)==null,"1.1.0 never offers 1.0.60");
        var patch = new Version(1,1,1);
        var patchBytes=JsonSerializer.SerializeToUtf8Bytes(r with { Version="1.1.1" });
        var patchManifest=JsonSerializer.SerializeToUtf8Bytes(new { Data=patchBytes,Signature=key.SignData(patchBytes,HashAlgorithmName.SHA256) });
        foreach(var old in new[]{ new Version(1,0,45),new Version(1,0,55),sixty,oneTen })
        {
            check(GitHubUpdates.Verify(patchManifest,old,pub)?.Version=="1.1.1","direct update from "+old);
            check(ReleaseHistory.Previous("1.1.1|"+old,patch)==old,"1.1.1 upgrade marker "+old);
        }
        check(GitHubUpdates.Verify(patchManifest,patch,pub)==null,"no repeated 1.1.1");
        var twitchVersion=new Version(1,1,2);
        var twitchData=JsonSerializer.SerializeToUtf8Bytes(r with { Version="1.1.2" });
        var twitchManifest=JsonSerializer.SerializeToUtf8Bytes(new {Data=twitchData,Signature=key.SignData(twitchData,HashAlgorithmName.SHA256)});
        foreach(var old in new[]{current,latest,five,next,sixty,oneTen,patch})
        {
            check(GitHubUpdates.Verify(twitchManifest,old,pub)?.Version=="1.1.2","update to 1.1.2 from "+old);
            check(ReleaseHistory.Previous("1.1.2|"+old+".0",twitchVersion)==old,"1.1.2 upgrade marker "+old);
        }
        check(GitHubUpdates.Verify(twitchManifest,twitchVersion,pub)==null,"no repeated 1.1.2");
        check(GitHubUpdates.Verify(patchManifest,twitchVersion,pub)==null,"no downgrade from 1.1.2");
        var dnsVersion=new Version(1,1,3);
        var dnsData=JsonSerializer.SerializeToUtf8Bytes(r with {Version="1.1.3"});
        var dnsManifest=JsonSerializer.SerializeToUtf8Bytes(new {Data=dnsData,Signature=key.SignData(dnsData,HashAlgorithmName.SHA256)});
        foreach(var old in new[]{ current,new Version(1,0,1),new Version(1,0,2),new Version(1,0,3),
            new Version(1,0,4),latest,five,next,sixty,oneTen,patch,twitchVersion })
        {
            check(GitHubUpdates.Verify(dnsManifest,old,pub)?.Version=="1.1.3","direct update to DNS release from "+old);
            check(ReleaseHistory.Previous("1.1.3|"+old+".0",dnsVersion)==old,"DNS release marker "+old);
        }
        check(GitHubUpdates.Verify(dnsManifest,dnsVersion,pub)==null,"no repeat of 1.1.3");
        check(GitHubUpdates.Verify(twitchManifest,dnsVersion,pub)==null,"no downgrade to 1.1.2");
        var vpnVersion=new Version(1,1,4);
        var vpnData=JsonSerializer.SerializeToUtf8Bytes(r with {Version="1.1.4"});
        var vpnManifest=JsonSerializer.SerializeToUtf8Bytes(new {Data=vpnData,Signature=key.SignData(vpnData,HashAlgorithmName.SHA256)});
        foreach(var old in new[]{current,new Version(1,0,1),new Version(1,0,2),new Version(1,0,3),
            new Version(1,0,4),latest,five,next,sixty,oneTen,patch,twitchVersion,dnsVersion})
        {
            check(GitHubUpdates.Verify(vpnManifest,old,pub)?.Version=="1.1.4","VPN upgrade from "+old);
            check(ReleaseHistory.Previous("1.1.4|"+old+".0",vpnVersion)==old,"VPN release marker "+old);
        }
        check(GitHubUpdates.Verify(vpnManifest,vpnVersion,pub)==null,"no repeat of 1.1.4");
        check(GitHubUpdates.Verify(dnsManifest,vpnVersion,pub)==null,"no downgrade to 1.1.3");
        signature[0]^=1;
        try {GitHubUpdates.Verify(Pack(),current,pub);check(false,"bad signature");}
        catch(CryptographicException){check(true,"bad signature rejected");}
        var progress=new Progress<int>();
        foreach(byte[] bad in new byte[][]{[1,2],[1,2,4],[1,2,3,4]})
        {
            try {await GitHubUpdates.CopyVerified(new MemoryStream(bad),Stream.Null,r,progress,default);check(false,"bad file");}
            catch(InvalidDataException){check(true,"invalid download rejected");}
        }
        try {await GitHubUpdates.CopyVerified(new MemoryStream(file),Stream.Null,r,progress,new(true));check(false,"cancel");}
        catch(OperationCanceledException){check(true,"cancelled");}
        if(args is ["--release",var folder])
        {
            var signed=GitHubUpdates.Verify(File.ReadAllBytes(Path.Combine(folder,"update.json")),new Version(0,0,0))!;
            check(Path.GetFileName(folder)=="v"+signed.Version && !string.IsNullOrWhiteSpace(signed.Notes),"release tag and notes");
            using var setup=File.OpenRead(Path.Combine(folder,"ZapretUI-Setup.exe"));
            await GitHubUpdates.CopyVerified(setup,Stream.Null,signed,progress,default);
            check(setup.Position==signed.Size,"verified installer");
        }
    }
}
