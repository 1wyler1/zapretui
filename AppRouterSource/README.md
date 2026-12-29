# ZapretUI.AppRouter for Windows x64

The service launches this helper without arguments for one authenticated session. It routes eligible new TCP connections and UDP datagrams from selected executables to the local Xray SOCKS5 listener. It does not configure a TUN device, modify routes or DNS, or write firewall rules.

## Build and offline checks

Use a normal, non-elevated PowerShell session with Visual Studio C++ x64 tools, Windows SDK, and the repository's WinDivert DLL and header.

```powershell
.\AppRouterSource\Build.ps1 -TestOnly
.\AppRouterSource\Build.ps1
```

The first command builds under the ignored `AppRouterSource\obj` directory and runs synthetic checks without opening WinDivert or making socket connections. The second runs the same checks before copying the executable to `ZapretUI\core\bin`. Refresh the main project integrity manifests before packaging a changed binary. Use a separate PowerShell session to avoid retaining compiler environment variables.

On build machines with MSVC but no Windows SDK, an offline alternative is to place the original signed [Microsoft.Windows.SDK.CPP](https://www.nuget.org/packages/Microsoft.Windows.SDK.CPP/10.0.26100.9457) and [Microsoft.Windows.SDK.CPP.x64](https://www.nuget.org/packages/Microsoft.Windows.SDK.CPP.x64/10.0.26100.9457) version 10.0.26100.9457 NuGet archives under `obj`. Verify both using `dotnet nuget verify --all`. The build script checks their SHA-256 digests and extracts the required headers, libraries and resource tools into the local build cache. It never installs SDK components into Windows.

The linker import library is generated locally by reading the existing DLL's export table. The IOCP relay is adapted from ProxyBridge. See [NOTICE](NOTICE.md) and [the upstream license](LICENSE.ProxyBridge).

## Service contract

Both standard streams must be pipes. The service validates the Xray image, owner, identity and request before spawning the helper, attaches it to its job, and writes one frame. Integers are unsigned little-endian 32-bit values. Each path is an independent string, including any commas and semicolons.

| Field | Constraints |
| --- | --- |
| Magic | `0x3155495A` |
| Xray PID | Alive in an interactive session |
| SOCKS port | 1024–65535 on 127.0.0.1, TCP listener owned by this Xray |
| Password | 32 lowercase ASCII hex bytes, nonzero GUID in N format. Username is fixed to `zui` |
| Path count | 1–32 distinct executable paths |
| Repeated path | Length in UTF-16 code units followed by UTF-16LE bytes with no NUL, up to 512 code units |

The helper writes one unbuffered `READY` line after validating the TCP listener, negotiating an authenticated UDP association, binding an exclusive TCP relay and starting the filter and workers. Xray assigns a separate UDP port for each association. The helper validates the port's owner and only sends to loopback. A closed input pipe or termination of the service job ends the session. No commands follow the initial frame. A dead Xray or lost TCP listener terminates the helper. No per-connection log is produced.

| Exit code | Meaning |
| --- | --- |
| 0 | Broker closed stdin |
| 10–12 | Invalid launch, frame or process identity |
| 13–16 | Winsock, listener ownership, adapter prefixes or SOCKS handshake failed |
| 17–20 | Exclusive listener, IOCP, WinDivert or worker startup failed |
| 21–23 | Pipe write failure, extra input or broken session |
| 42–45 | Listener, packet loop or Xray session lost |

## Scope and limits

- WinDivert's network layer receives candidate packets before the ordinary strategy. It cannot filter by PID in the driver. Unmatched outbound packets are passed on unchanged. Only the local relay reflections are returned below the strategy. Expect some CPU cost even for direct connections.
- Executable image paths use case-insensitive Unicode ordinal comparison. A process must match both the Xray user's SID and session. The helper does not launch user paths. Loopback, private or on-link destinations, conventional DNS and reserved service ports stay outside proxying. IPv6 proxying currently covers global unicast 2000::/3. Only explicitly selected executables qualify, including any separate helper processes.
- The owner of a connection is identified from Windows owner tables. TCP checks the complete tuple when the SYN arrives and again on relay acceptance. UDP checks the local binding from each received batch and revalidates the owner before sending through SOCKS and before delivering replies. Unresolved or ambiguous ownership remains direct. There is no kill switch. The operating system can reuse an endpoint between capture and lookup.
- The TCP relay binds an OS-assigned dual-stack port exclusively. The inbound filter discards real network connections to that port. The relay additionally verifies its pending flow, peer, local address and owner. An external firewall may still prevent local reflection. The helper never adds allow rules.
- Live checks require separate authorization. Verify selected and unselected executables, IPv4/IPv6, TCP/UDP, changed PID, concurrent applications, port conflicts, a running strategy and cleanup on EOF/job termination. Offline tests alone cannot establish that the user's network and firewall allow these flows.
