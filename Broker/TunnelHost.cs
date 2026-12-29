using System.Diagnostics;
using System.Net;
using System.Text;

namespace ZapretUI.Services;

// One host per authenticated UI pipe. A disconnected pipe, a dead VPN client
// or a stopped service must not leave the adapter carrying other applications.
internal sealed class TunnelHost : IDisposable
{
    internal sealed class Failure(string code) : IOException
    {
        internal string Code { get; } = code;
    }

    private Process? _router, _client;
    private RuntimeIntegrity? _integrity;
    private JobObject? _job;
    private readonly object _gate = new();
    private bool _applications;

    internal bool Running
    {
        get { lock (_gate) return _router is { HasExited:false } && _client is { HasExited:false }; }
    }

    internal bool RoutesReady
    {
        get { lock (_gate) return Running && (_applications || VpnTunnel.Ready()); }
    }

    // Length-prefixed UTF-16 paths are never command lines or wildcard expressions.
    // stdin stays open for the entire session. No secrets in arguments or on disk.
    internal static byte[] ApplicationFrame(TunnelRequest request,int clientPid)
    {
        VpnTunnel.Validate(request);
        if(request.Full || clientPid <= 0) throw new InvalidDataException();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer,Encoding.Unicode,true);
        writer.Write(0x3155495A);
        writer.Write(clientPid);
        writer.Write(request.Port);
        writer.Write(Encoding.ASCII.GetBytes(request.LocalId.ToString("N")));
        writer.Write(request.Apps.Length);
        var encoding = new UnicodeEncoding(false,false,true);
        foreach (var path in request.Apps)
        {
            writer.Write(path.Length);
            writer.Write(encoding.GetBytes(path));
        }
        return buffer.ToArray();
    }

    internal async Task StartAsync(TunnelRequest request,Process client,string verifiedImage,string corePath,CancellationToken ct)
    {
        VpnTunnel.Validate(request);
        var dir=Path.Combine(corePath,request.Full ? "ai" : "bin");
        var config=request.Full ? VpnTunnel.Router(request,verifiedImage) : null;
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(14));
        var token=limit.Token;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                if (request.Full && !await VpnTunnel.WaitForReleaseAsync(null, token)) throw new Failure(VpnTunnel.Busy);
                if (client.HasExited || !NetworkService.IsImage(client.Id,verifiedImage) ||
                    !ListenerOwner.Owns(client.Id,[new IPEndPoint(IPAddress.Loopback,request.Port)]))
                    throw new Failure(VpnTunnel.Bridge);
                try
                {
                    await StartRouterAsync(request, client, corePath, dir, config, token);
                    return;
                }
                catch (Failure e) when (e.Code == VpnTunnel.Stopped && attempt == 0 && !client.HasExited)
                {
                    // A driver may still be releasing the old handle after the NIC
                    // disappeared. Only retry an early exit, never a validation error.
                    await StopAsync(token);
                    await Task.Delay(350,token);
                }
            }
        }
        catch(OperationCanceledException) when(!ct.IsCancellationRequested)
        {
            Dispose();
            throw new Failure(request.Full ? VpnTunnel.Routes : VpnTunnel.AppLaunch);
        }
        catch {Dispose(); throw;}
    }

    private async Task StartRouterAsync(TunnelRequest request,Process client,string corePath,string dir,string? config,CancellationToken token)
    {
        Process router;
        lock(_gate)
        {
            if(_router!=null) throw new InvalidOperationException();
            try { _integrity=RuntimeIntegrity.Verify(corePath,includeVpn:true); }
            catch(IOException) { throw new Failure(VpnTunnel.Integrity); }
            token.ThrowIfCancellationRequested();
            _client=Process.GetProcessById(client.Id);
            if(client.HasExited || _client.HasExited) throw new IOException();
            _job=new JobObject();
            _applications = !request.Full;
            var start=new ProcessStartInfo(Path.Combine(dir,request.Full ? "xray.exe" : VpnTunnel.AppBinary),
                request.Full ? "run -c stdin:" : "") {
                WorkingDirectory=dir,UseShellExecute=false, CreateNoWindow=true,RedirectStandardInput=true,
                StandardInputEncoding=new UTF8Encoding(false),RedirectStandardOutput=true,RedirectStandardError=true
            };
            // No inherited Xray resource paths or command overrides.
            foreach(var name in start.Environment.Keys.Where(k=>k.StartsWith("XRAY",StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(name);
            router=_router=Process.Start(start) ?? throw new IOException();
            if(!_job.AddProcess(router.Handle)) throw new IOException();
            _client.Exited += ClientExited;
            _client.EnableRaisingEvents=true;
        }
        _=Drain(router.StandardError.BaseStream);
        if (!request.Full)
        {
            // This process cannot fall back to a system-wide adapter.
            var frame = ApplicationFrame(request,client.Id);
            try
            {
                var input=router.StandardInput.BaseStream;
                await input.WriteAsync(frame.AsMemory(),token);
                await input.FlushAsync(token);
                var ready=await router.StandardOutput.ReadLineAsync(token);
                if (ready != "READY" || !Running) throw new Failure(VpnTunnel.AppLaunch);
                _=Drain(router.StandardOutput.BaseStream);
            }
            finally { Array.Clear(frame); }
            return;
        }
        _=Drain(router.StandardOutput.BaseStream);
        try
        {
            await router.StandardInput.WriteAsync(config!.AsMemory(),token);
            router.StandardInput.Close();
        }
        catch (IOException) when (router.HasExited) { throw new Failure(VpnTunnel.Stopped); }
        while(Running)
        {
            token.ThrowIfCancellationRequested();
            if(VpnTunnel.Ready())
            {
                await Task.Delay(250,token);
                if(Running && VpnTunnel.Ready()) return;
            }
            await Task.Delay(100,token);
        }
        throw new Failure(VpnTunnel.Stopped);
    }

    internal async Task StopAsync(CancellationToken ct)
    {
        int? previous;
        lock (_gate)
        {
            if (_router == null) return;
            bool apps = _applications;
            previous = apps ? null : VpnTunnel.DeviceIndex();
            Dispose();
            if (apps) return;
        }
        if (!await VpnTunnel.WaitForReleaseAsync(previous, ct)) throw new Failure(VpnTunnel.Busy);
    }

    private static async Task Drain(Stream stream)
    {
        try { await stream.CopyToAsync(Stream.Null); }
        catch(Exception e) when(e is IOException or ObjectDisposedException) {}
    }

    private void ClientExited(object? sender,EventArgs e)
    {
        lock(_gate)
        {
            if(ReferenceEquals(_client,sender)) Dispose();
        }
    }

    public void Dispose()
    {
        lock(_gate)
        {
            _client?.Dispose();
            _client=null;
            if (_applications && _router != null)
            {
                try
                {
                    _router.StandardInput.Close();
                    _router.WaitForExit(900);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) {}
            }
            _applications=false;
            _job?.Dispose();
            _job=null;
            if(_router!=null)
            {
                try
                {
                    if(!_router.HasExited && !_router.WaitForExit(600)) _router.Kill();
                    _router.WaitForExit(1800);
                }
                catch(Exception e) when(e is InvalidOperationException or System.ComponentModel.Win32Exception) {}
                finally { _router.Dispose(); _router=null; }
            }
            _integrity?.Dispose();
            _integrity=null;
        }
    }
}
