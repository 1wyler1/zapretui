using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using ZapretUI.Services;

internal class BrokerChecks
{
    private static int count;
    private static void Check(bool ok,string message)
    {
        if(!ok) throw new Exception(message);
        count++;
    }

    static async Task Main(string[] args)
    {
        if(args is ["--test-client",string token] && Guid.TryParseExact(token,"N",out _))
        {
            using var connection=BrokerClient.Connect("ZapretUI.Test."+token);
            await BrokerProtocol.Send(connection,new BrokerRequest(Operation.Status),default);
            var response=await BrokerProtocol.Read<BrokerReply>(connection,default);
            if(response.Pid!=Environment.ProcessId) throw new IOException();
            return;
        }
        byte[][] files=["example.org\n"u8.ToArray(),[],[]];
        var q=new BrokerRequest(Operation.Start,"V3",Lists:files);
        foreach(var item in StrategyStore.Load())
            Check(BrokerProtocol.Resolve(q with {Code=item.ShortCode}).Args.SequenceEqual(item.Args),item.Name);
        var plan=new AdaptivePlan("V3","V3","V3","S1","V1","V6");
        Check(BrokerProtocol.Resolve(q with {Code="A1",Plan=plan}).Plan==plan,"fixed adaptive plan");
        foreach(var bad in new[]{q with {Code="unknown"},q with {Code="A1",Plan=plan with {Discord="unknown"}},
            q with {Lists=[[],[]]},q with {Lists=[[0],[],[]]},q with {Lists=[new byte[BrokerProtocol.ListLimit+1],[],[]]}})
        {
            try { BrokerProtocol.Resolve(bad); Check(false,"unsafe request accepted"); }
            catch(InvalidDataException) { count++; }
        }
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct=deadline.Token;
        using var user=WindowsIdentity.GetCurrent();
        var name="ZapretUI.Test."+Guid.NewGuid().ToString("N");
        using var server=NetworkService.CreatePipe(name,user.User!);
        var waiting=server.WaitForConnectionAsync(ct);
        using var client=BrokerClient.Connect(name);
        await waiting;
        Check(!BrokerClient.TrustedServer(client),"reject normal user as service");
        Check(client.GetAccessControl().GetOwner(typeof(SecurityIdentifier))!.Equals(user.User),"read pipe owner");
        Check(NetworkService.GetNamedPipeClientProcessId(server.SafePipeHandle,out int pid) && pid==Environment.ProcessId,"client PID");
        Check(NetworkService.IsImage(pid,Environment.ProcessPath!),"expected image");
        Check(!NetworkService.IsImage(pid,Environment.ProcessPath!+".other"),"reject other image");

        var root=Directory.CreateTempSubdirectory("ZapretUI-Broker-");
        try
        {
            NetworkService.WriteLists(root.FullName,files);
            Check(File.ReadAllBytes(Path.Combine(root.FullName,BrokerProtocol.ListNames[0])).SequenceEqual(files[0]),"snapshot");
            var task=NetworkService.Session(server,root.FullName,0,ct);
            async Task<BrokerReply> Call(BrokerRequest cmd)
            {
                await BrokerProtocol.Send(client,cmd,ct);
                return await BrokerProtocol.Read<BrokerReply>(client,ct);
            }
            Check((await Call(new(Operation.Status))) is {Pid:0,Error:null},"service status");
            Check((await Call(q with {Code="unknown"})).Error!=null,"reject unknown profile");
            Check((await Call(new((Operation)999))).Error!=null,"reject unknown operation");
            Check((await Call(new(Operation.Stop))) is {Pid:0,Error:null},"idempotent stop");
            await BrokerProtocol.Send(client,new { Action=1,Arguments="unexpected" },ct);
            try { await task; Check(false,"extra argument accepted"); } catch(JsonException) {count++;}
        }
        finally { root.Delete(true); }
        using var oversized=new MemoryStream(BitConverter.GetBytes(int.MaxValue));
        try { await BrokerProtocol.Read<BrokerRequest>(oversized,ct); Check(false,"frame size"); }
        catch(InvalidDataException) { count++; }
        string id=Guid.NewGuid().ToString("N");
        using var second=NetworkService.CreatePipe("ZapretUI.Test."+id,user.User!);
        var start=new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false,CreateNoWindow=true };
        if(Path.GetFileNameWithoutExtension(start.FileName)=="dotnet") start.ArgumentList.Add(typeof(BrokerChecks).Assembly.Location);
        start.ArgumentList.Add("--test-client");
        start.ArgumentList.Add(id);
        using var child=System.Diagnostics.Process.Start(start)!;
        await second.WaitForConnectionAsync(ct);
        Check(NetworkService.GetNamedPipeClientProcessId(second.SafePipeHandle,out int childId) && childId==child.Id,"child process identity");
        Check(NetworkService.IsImage(childId,Environment.ProcessPath!), "peer image path");
        Check((await BrokerProtocol.Read<BrokerRequest>(second,ct)).Action==Operation.Status,"child request");
        await BrokerProtocol.Send(second,new BrokerReply(childId),ct);
        await child.WaitForExitAsync(ct);
        Check(child.ExitCode==0,"child received reply");
        try { await BrokerProtocol.Read<BrokerRequest>(second,ct); Check(false,"peer should disconnect"); }
        catch(IOException) {count++;}
        Console.WriteLine($"PASS {count} broker checks");
    }
}
