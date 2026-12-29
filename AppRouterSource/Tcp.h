#pragma once
#include "Socks.h"

extern "C" BOOL relay_pool_start(void);
extern "C" BOOL relay_start(SOCKET,SOCKET);

namespace router {
struct Tracked {
    Flow flow;
    UINT16 tag{};
    DWORD pid{};
    ULONGLONG touched{};
    bool claimed{};
    int fin{};
};
struct Tracking {
    std::mutex guard;
    std::map<Flow,Tracked> byFlow;
    std::map<UINT16,Flow> byTag;
    UINT16 next=10000;

    void remove(std::map<Flow,Tracked>::iterator it) {
        byTag.erase(it->second.tag);
        byFlow.erase(it);
    }
    void prune() {
        std::lock_guard lock(guard);
        auto now=GetTickCount64();
        for(auto it=byFlow.begin();it!=byFlow.end();) {
            auto& t=it->second;
            auto ttl=(t.fin==3 || !t.claimed) ? 30000u : 7200000u;
            if(now-t.touched>ttl) remove(it++);
            else ++it;
        }
    }
    bool claim(const Flow& peer,Tracked& out) {
        std::lock_guard lock(guard);
        auto slot=byTag.find(peer.src);
        if(slot==byTag.end()) return false;
        auto& f=slot->second;
        if(f.v6!=peer.v6 || f.local!=peer.local || f.remote!=peer.remote) return false;
        auto& t=byFlow.at(f);
        if(t.claimed) return false;
        t.claimed=true;
        out=t;
        return true;
    }
    enum Choice { Direct, Reflect, Drop };
    Choice decide(const Flow& f,bool returning,bool fresh,DWORD candidate,bool fin,bool rst,UINT16 listener,
                  UINT16& from,UINT16& to) {
        std::lock_guard lock(guard);
        auto pos=byFlow.end();
        if(returning) {
            auto slot=byTag.find(f.dst);
            if(slot==byTag.end() || slot->second.local!=f.local ||
               slot->second.remote!=f.remote || slot->second.v6!=f.v6) return Drop;
            pos=byFlow.find(slot->second);
            if(pos==byFlow.end()) return Drop;
            from=pos->first.dst;
            to=pos->first.src;
        } else {
            pos=byFlow.find(f);
            if(fresh && pos!=byFlow.end() &&
               (!candidate || candidate!=pos->second.pid || pos->second.claimed)) {
                remove(pos);
                pos=byFlow.end();
            }
            if(pos==byFlow.end()) {
                if(!fresh || !candidate) return Direct;
                if(byFlow.size()>=16384) return Drop;
                // The synthetic peer port disambiguates clients reusing a local
                // port against several different remote ports on the same host.
                do {
                    if(++next>=65000) next=10000;
                } while(byTag.contains(next) || next==listener);
                pos=byFlow.emplace(f,Tracked{f,next,candidate}).first;
                byTag.emplace(next,f);
            }
            from=pos->second.tag;
            to=listener;
        }
        auto& state=pos->second;
        state.touched=GetTickCount64();
        if(fin) state.fin|= returning ? 2 : 1;
        if(rst) remove(pos);
        return Reflect;
    }
};
static Tracking tracking;
static Socket listener;
static UINT16 relayPort;
static bool openListener() {
    // The TCP stack needs the original interface's address on both families.
    // Bind before capture. Do not listen until the inbound guard is live.
    listener.s=socket(AF_INET6,SOCK_STREAM,IPPROTO_TCP);
    sockaddr_in6 addr{};
    addr.sin6_family=AF_INET6;
    int len=sizeof(addr);
    auto p=reinterpret_cast<sockaddr*>(&addr);
    if(listener.s==INVALID_SOCKET || !listener.option(IPPROTO_IPV6,IPV6_V6ONLY,0) ||
       !listener.option(SOL_SOCKET,SO_EXCLUSIVEADDRUSE,1) || bind(listener.s,p,len) ||
       getsockname(listener.s,p,&len)) return false;
    relayPort=ntohs(addr.sin6_port);
    return relayPort>=1024 && relayPort!=settings.port && !servicePort(relayPort);
}
static Ip ipv6OrMapped(const sockaddr_in6& sa,bool v6) {
    return address(sa.sin6_addr.u.Byte+(v6?0:12),v6);
}
static DWORD WINAPI handshake(void* arg) {
    Socket incoming(reinterpret_cast<SOCKET>(arg));
    Socket control;
    sockaddr_in6 here{},peer{};
    int n=sizeof(here);
    if(getsockname(incoming.s,reinterpret_cast<sockaddr*>(&here),&n) ||
       getpeername(incoming.s,reinterpret_cast<sockaddr*>(&peer),&n)) return 0;
    bool v6=!IN6_IS_ADDR_V4MAPPED(&peer.sin6_addr);
    Flow f{v6,ipv6OrMapped(here,v6),ipv6OrMapped(peer,v6),ntohs(peer.sin6_port),0};
    Tracked t;
    if(!tracking.claim(f,t) || tcpOwner(t.flow)!=t.pid || !selected(t.pid) ||
       !socks(control,&t.flow)) return 0;
    incoming.option(IPPROTO_TCP,TCP_NODELAY,1);
    control.option(SOL_SOCKET,SO_RCVTIMEO,0);
    control.option(SOL_SOCKET,SO_SNDTIMEO,0);
    if(relay_start(incoming.s,control.s)) {
        incoming.take();
        control.take();
    }
    return 0;
}
static DWORD WINAPI acceptWorker(void*) {
    static volatile LONG jobs=0;
    for(;;) {
        Socket incoming(accept(listener.s,nullptr,nullptr));
        if(incoming.s==INVALID_SOCKET) {
            if(WSAGetLastError()==WSAECONNRESET) continue;
            ExitProcess(42);
        }
        if(InterlockedIncrement(&jobs)>128) {InterlockedDecrement(&jobs); continue;}
        auto worker=[](void* arg)->DWORD {
            handshake(arg);
            InterlockedDecrement(&jobs);
            return 0;
        };
        auto accepted=incoming.take();
        if(!QueueUserWorkItem(worker,reinterpret_cast<void*>(accepted),WT_EXECUTELONGFUNCTION)) {
            InterlockedDecrement(&jobs);
            closesocket(accepted);
        }
    }
}
}
