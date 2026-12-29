#pragma once
#include "Socks.h"
#include <deque>
namespace router {
static HANDLE capture=INVALID_HANDLE_VALUE;
// Local reflection belongs below the regular strategy in the WinDivert
// priority order. Never send an unrelated application's packet here.
static HANDLE reflected=INVALID_HANDLE_VALUE;
static constexpr size_t maxDatagram=65507-22;

// Reconstruct replies solely for destinations this process actually contacted.
// Keep the original interface metadata and never expose a UDP relay on the LAN.
static size_t udpReply(Byte* pkt,size_t capacity,const Flow& f,const Byte* data,size_t n) {
    size_t h=f.v6 ? sizeof(WINDIVERT_IPV6HDR) : sizeof(WINDIVERT_IPHDR);
    size_t len=sizeof(WINDIVERT_UDPHDR)+n;
    if(n>maxDatagram || h+len>capacity) return 0;
    memset(pkt,0,h+sizeof(WINDIVERT_UDPHDR));
    if(f.v6) {
        auto ip=reinterpret_cast<PWINDIVERT_IPV6HDR>(pkt);
        ip->Version=6; ip->NextHdr=IPPROTO_UDP; ip->Length=htons(UINT16(len)); ip->HopLimit=64;
        memcpy(ip->SrcAddr,f.remote.data(),16); memcpy(ip->DstAddr,f.local.data(),16);
    } else {
        auto ip=reinterpret_cast<PWINDIVERT_IPHDR>(pkt);
        ip->Version=4; ip->HdrLength=5; ip->TTL=64; ip->Protocol=IPPROTO_UDP;
        ip->Length=htons(UINT16(h+len));
        memcpy(&ip->SrcAddr,f.remote.data(),4); memcpy(&ip->DstAddr,f.local.data(),4);
    }
    auto udp=reinterpret_cast<PWINDIVERT_UDPHDR>(pkt+h);
    udp->SrcPort=htons(f.dst); udp->DstPort=htons(f.src); udp->Length=htons(UINT16(len));
    memcpy(udp+1,data,n);
    return h+len;
}
struct UdpJob {
    Flow f;
    WINDIVERT_ADDRESS origin;
    std::vector<Byte> frame;
};
struct UdpSession {
    Flow key;
    DWORD pid;
    Handle wake{CreateEventW(nullptr,FALSE,FALSE,nullptr)};
    std::deque<UdpJob> queue;
    std::map<Flow,WINDIVERT_ADDRESS> peers;
    Socket control,udp;
    UINT16 assignedPort=0;
    ULONGLONG updated=GetTickCount64();

    bool init() {
        udp.s=socket(AF_INET,SOCK_DGRAM,IPPROTO_UDP);
        auto local=proxyAddress();
        local.sin_port=0;
        if(udp.s==INVALID_SOCKET || !udp.option(SOL_SOCKET,SO_EXCLUSIVEADDRUSE,1) ||
           bind(udp.s,reinterpret_cast<sockaddr*>(&local),sizeof(local)) || !endpoint(udp,local) ||
           !listenersOwned() || !socks(control,nullptr,ntohs(local.sin_port),&assignedPort)) return false;
        auto proxy=proxyAddress();
        proxy.sin_port=htons(assignedPort);
        return !connect(udp.s,reinterpret_cast<sockaddr*>(&proxy),sizeof(proxy));
    }
    bool receive(Byte* data,size_t n,Byte* packet) {
        size_t offset=0;
        Flow reply=key;
        if(!decodeUdp(data,n,reply,offset)) return true;
        auto peer=peers.find(reply);
        if(peer==peers.end()) return true;
        auto addr=peer->second;
        auto len=udpReply(packet,65536,reply,data+offset,n-offset);
        addr.Outbound=0;
        addr.IPChecksum=addr.UDPChecksum=addr.TCPChecksum=0;
        if(len && WinDivertHelperCalcChecksums(packet,UINT(len),&addr,0))
            WinDivertSend(reflected,packet,UINT(len),nullptr,&addr);
        updated=GetTickCount64();
        return true;
    }
    void run();
};
static std::mutex udpLock;
static std::map<Flow,std::unique_ptr<UdpSession>> sessions;
static size_t queuedBytes=0;
static DWORD WINAPI udpWorker(void* arg) {
    auto u=static_cast<UdpSession*>(arg);
    if(u->init()) u->run();
    std::lock_guard lock(udpLock);
    for(auto& job:u->queue) queuedBytes-=job.frame.size();
    Flow key=u->key;
    sessions.erase(key);
    return 0;
}
inline void UdpSession::run() {
    Handle event(WSACreateEvent());
    if(!event.value || WSAEventSelect(udp.s,event.value,FD_READ|FD_CLOSE)) return;
    auto buffer=std::make_unique<Byte[]>(65536);
    auto packet=std::make_unique<Byte[]>(65536);
    HANDLE waits[]{wake.value,event.value};
    while(GetTickCount64()-updated<90000) {
        auto rc=WaitForMultipleObjects(2,waits,FALSE,3000);
        if(rc==WAIT_FAILED || !client.alive()) return;
        std::deque<UdpJob> pending;
        {
            std::lock_guard lock(udpLock);
            pending.swap(queue);
            for(auto& job:pending) queuedBytes-=job.frame.size();
        }
        if(!pending.empty() && (udpOwner(key)!=pid || !selected(pid) || !relayOwned(assignedPort))) return;
        for(auto& job:pending) {
            if(peers.size()>=256 && !peers.contains(job.f)) peers.erase(peers.begin());
            peers[job.f]=job.origin;
            int sent=send(udp.s,reinterpret_cast<char*>(job.frame.data()),int(job.frame.size()),0);
            if(sent==SOCKET_ERROR && WSAGetLastError()!=WSAEWOULDBLOCK) return;
            updated=GetTickCount64();
        }
        WSANETWORKEVENTS events{};
        if(WSAEnumNetworkEvents(udp.s,event.value,&events) || (events.lNetworkEvents & FD_CLOSE)) return;
        if(events.lNetworkEvents&FD_READ) {
            if(udpOwner(key)!=pid || !selected(pid) || !relayOwned(assignedPort)) return;
            for(int i=0;i<64;i++) {
                int n=recv(udp.s,reinterpret_cast<char*>(buffer.get()),65536,0);
                if(n<0) {
                    if(WSAGetLastError()!=WSAEWOULDBLOCK) return;
                    break;
                }
                if(!receive(buffer.get(),size_t(n),packet.get())) return;
            }
        }
    }
}
static void submitUdp(const Flow& f,DWORD pid,const WINDIVERT_ADDRESS& origin,const void* bytes,size_t n) {
    if(n>maxDatagram) return;
    auto key=f;
    key.remote={}; key.dst=0;
    std::lock_guard lock(udpLock);
    if(queuedBytes+n+22>8*1024*1024) return;
    auto it=sessions.find(key);
    if(it==sessions.end()) {
        if(sessions.size()>=128) return;
        auto u=std::make_unique<UdpSession>();
        u->key=key;
        u->pid=pid;
        if(!u->wake.value) return;
        it=sessions.emplace(key,std::move(u)).first;
        Handle thread(CreateThread(nullptr,0,udpWorker,it->second.get(),0,nullptr));
        if(!thread.value) {sessions.erase(it); return;}
    }
    auto& u=*it->second;
    if(u.pid!=pid || u.queue.size()>=128) return;
    std::vector<Byte> frame((f.v6?22:10)+n);
    size_t prefix=3+encodeTarget(frame.data()+3,f.v6,f.remote,f.dst);
    if(n) memcpy(frame.data()+prefix,bytes,n);
    queuedBytes+=frame.size();
    u.queue.push_back({f,origin,std::move(frame)});
    SetEvent(u.wake.value);
}
}
