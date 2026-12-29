// ZapretUI.AppRouter. One immutable, authenticated session per broker-owned job.
// The packet reflection technique and IOCP pool originate from ProxyBridge (MIT).
#include "Tcp.h"
#include "Udp.h"

namespace router {
static std::vector<Prefix> prefixes;
static void replaceAddresses(PWINDIVERT_IPHDR ip,PWINDIVERT_IPV6HDR ip6) {
    if(ip) std::swap(ip->SrcAddr,ip->DstAddr);
    else for(unsigned j=0;j<4;++j) std::swap(ip6->SrcAddr[j],ip6->DstAddr[j]);
}
static bool routePacket(Byte* data,UINT n,WINDIVERT_ADDRESS& a,BatchOwners& batch) {
    if(!a.Outbound) return false; // physical inbound packets to the private relay only
    PWINDIVERT_IPHDR ip=nullptr;
    PWINDIVERT_IPV6HDR ip6=nullptr;
    PWINDIVERT_TCPHDR tcp=nullptr;
    PWINDIVERT_UDPHDR udp=nullptr;
    PVOID payload=nullptr;
    UINT bytes=0;
    if(!WinDivertHelperParsePacket(data,n,&ip,&ip6,nullptr,nullptr,nullptr,&tcp,&udp,&payload,&bytes,nullptr,nullptr)
       || (!ip && !ip6) || (!tcp && !udp)) return true;
    Flow f;
    f.v6=ip6!=nullptr;
    f.local=f.v6 ? address(ip6->SrcAddr,true) : address(&ip->SrcAddr,false);
    f.remote=f.v6 ? address(ip6->DstAddr,true) : address(&ip->DstAddr,false);
    f.src=ntohs(tcp ? tcp->SrcPort : udp->SrcPort);
    f.dst=ntohs(tcp ? tcp->DstPort : udp->DstPort);
    bool returning=tcp && f.src==relayPort;
    if(!returning && !routeAllowed(f,prefixes)) return true;
    if(udp) {
        auto pid=batch.lookup(f,[](const Flow& item){
            DWORD candidate=udpOwner(item);
            return selected(candidate)?candidate:0u;
        });
        if(!pid) return true;
        submitUdp(f,pid,a,payload,bytes);
        return false;
    }
    bool syn=tcp->Syn && !tcp->Ack && !returning;
    DWORD pid=syn ? tcpOwner(f) : 0;
    if(pid && !selected(pid)) pid=0;
    UINT16 src=0,dst=0;
    auto verdict=tracking.decide(f,returning,syn,pid,tcp->Fin!=0,tcp->Rst!=0,relayPort,src,dst);
    if(verdict!=Tracking::Reflect) return verdict==Tracking::Direct;
    tcp->SrcPort=htons(src); tcp->DstPort=htons(dst);
    replaceAddresses(ip,ip6);
    a.Outbound=0;
    return WinDivertHelperCalcChecksums(data,n,&a,0)!=0;
}
static DWORD WINAPI packetWorker(void*) {
    constexpr UINT capacity=256*1024;
    auto storage=std::make_unique<Byte[]>(capacity);
    WINDIVERT_ADDRESS addresses[64];
    auto last=GetTickCount64();
    for(;;) {
        UINT size=0,addrBytes=sizeof(addresses);
        if(!WinDivertRecvEx(capture,storage.get(),capacity,&size,0,addresses,&addrBytes,nullptr)) ExitProcess(43);
        BatchOwners batch;
        auto packet=storage.get();
        for(UINT i=0;i<addrBytes/sizeof(WINDIVERT_ADDRESS) && size;++i) {
            auto& addr=addresses[i];
            UINT remain=0;
            if(i+1<addrBytes/sizeof(WINDIVERT_ADDRESS)) {
                if(!WinDivertHelperParsePacket(packet,size,nullptr,nullptr,nullptr,nullptr,nullptr,
                                               nullptr,nullptr,nullptr,nullptr,nullptr,&remain) || remain>=size) break;
            }
            auto len=size-remain;
            if(routePacket(packet,len,addr,batch))
                WinDivertSend(addr.Outbound?capture:reflected,packet,len,nullptr,&addr);
            packet+=len;
            size=remain;
        }
        if(GetTickCount64()-last>15000) {
            tracking.prune();
            std::vector<Prefix> current;
            if(readLan(current)) prefixes.swap(current);
            last=GetTickCount64();
        }
    }
}
static DWORD WINAPI watchdog(void*) {
    while(WaitForSingleObject(client.value,2000)==WAIT_TIMEOUT)
        if(!listenersOwned() && !listenersOwned()) ExitProcess(44);
    ExitProcess(45);
}
static bool start(LPTHREAD_START_ROUTINE fn) {
    Handle h(CreateThread(nullptr,0,fn,nullptr,0,nullptr));
    return h.value!=nullptr;
}
static int run(int argc) {
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    auto in=GetStdHandle(STD_INPUT_HANDLE), out=GetStdHandle(STD_OUTPUT_HANDLE);
    if(argc!=1 || GetFileType(in)!=FILE_TYPE_PIPE || GetFileType(out)!=FILE_TYPE_PIPE) return 10;
    auto read=[in](void* dest,DWORD n) {
        auto p=static_cast<Byte*>(dest);
        while(n) {
            DWORD got=0;
            if(!ReadFile(in,p,n,&got,nullptr) || !got) return false;
            p+=got; n-=got;
        }
        return true;
    };
    if(!parse(settings,read)) return 11;
    if(!verifyClient()) return 12;
    WSADATA ws{};
    if(WSAStartup(MAKEWORD(2,2),&ws)) return 13;
    for(int i=0;!listenersOwned();++i) {
        if(i==20 || !client.alive()) return 14;
        Sleep(50);
    }
    if(!readLan(prefixes)) return 15;
    {
        UdpSession probe;
        if(!probe.init()) return 16;
    }
    if(!openListener()) return 17;
    if(!relay_pool_start()) return 18;
    auto expr=filterFor(relayPort);
    reflected=WinDivertOpen("false",WINDIVERT_LAYER_NETWORK,-1000,WINDIVERT_FLAG_SEND_ONLY);
    if(reflected==INVALID_HANDLE_VALUE) return 19;
    capture=WinDivertOpen(expr.c_str(),WINDIVERT_LAYER_NETWORK,1000,0);
    if(capture==INVALID_HANDLE_VALUE) return 19;
    if(!start(packetWorker) || listen(listener.s,SOMAXCONN) || !start(acceptWorker) || !start(watchdog)) return 20;
    DWORD n=0;
    if(!WriteFile(out,"READY\n",6,&n,nullptr) || n!=6) return 21; // unbuffered
    Byte extra=0;
    if(ReadFile(in,&extra,1,&n,nullptr)) return n==0 ? 0 : 22;
    return GetLastError()==ERROR_BROKEN_PIPE ? 0 : 23;
}
}
int wmain(int argc,wchar_t**) {
    // All workers, sockets and WinDivert handles are process-scoped. Avoid
    // destructing shared tables on the CRT exit path while workers are live.
    int result=router::run(argc);
    ExitProcess(UINT(result));
}
