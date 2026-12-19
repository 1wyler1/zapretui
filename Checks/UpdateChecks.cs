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
