#pragma once
#include "Owner.h"

namespace router {
struct Socket {
    SOCKET s=INVALID_SOCKET;
    Socket()=default;
    explicit Socket(SOCKET value):s(value) {}
    Socket(const Socket&)=delete;
    Socket& operator=(const Socket&)=delete;
    ~Socket() { if(s!=INVALID_SOCKET) closesocket(s); }
    SOCKET take() { return std::exchange(s,INVALID_SOCKET); }
    bool option(int level,int name,int val) {
        return setsockopt(s,level,name,reinterpret_cast<char*>(&val),sizeof(val))==0;
    }
    bool transfer(void* data,int bytes,bool writing) {
        auto p=static_cast<char*>(data);
        while(bytes>0) {
            int n=writing ? send(s,p,bytes,0) : recv(s,p,bytes,0);
            if(n<=0) return false;
            p+=n;
            bytes-=n;
        }
        return true;
    }
};
static sockaddr_in proxyAddress() {
    sockaddr_in a{};
    a.sin_family=AF_INET;
    a.sin_addr.s_addr=htonl(INADDR_LOOPBACK);
    a.sin_port=htons(UINT16(settings.port));
    return a;
}
static bool endpoint(Socket& s,sockaddr_in& a,bool remote=false) {
    int len=sizeof(a);
    auto sa=reinterpret_cast<sockaddr*>(&a);
    return (remote ? getpeername(s.s,sa,&len) : getsockname(s.s,sa,&len))==0 &&
           a.sin_family==AF_INET && a.sin_addr.s_addr==htonl(INADDR_LOOPBACK);
}
static size_t encodeTarget(Byte *p,bool v6,const Ip& ip,UINT16 port) {
    size_t n=v6 ? 16 : 4;
    p[0]=v6 ? 4 : 1;
    memcpy(p+1,ip.data(),n);
    p[n+1]=Byte(port>>8);
    p[n+2]=Byte(port);
    return n+3;
}
static bool decodeUdp(const Byte* p,size_t size,Flow& f,size_t& offset) {
    if(size<10 || p[0] || p[1] || p[2] || p[3]!=(f.v6?4:1)) return false;
    offset=f.v6 ? 22 : 10;
    if(size<offset) return false;
    f.remote=address(p+4,f.v6);
    f.dst=UINT16((p[offset-2]<<8)|p[offset-1]);
    return !servicePort(f.dst) && publicIP(f.v6,f.remote);
}
// Only RFC 1929 authentication; never negotiate anonymous fallback, names, HTTP or chains.
// Verify the accepted server-side tuple before transmitting a credential.
static bool socks(Socket& control,const Flow* target,UINT16 udpPort=0,UINT16* boundPort=nullptr) {
    auto proxy=proxyAddress();
    control.s=socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);
    if(control.s==INVALID_SOCKET || !control.option(SOL_SOCKET,SO_SNDTIMEO,2500) ||
       !control.option(SOL_SOCKET,SO_RCVTIMEO,2500) || !control.option(IPPROTO_TCP,TCP_NODELAY,1) ||
       connect(control.s,reinterpret_cast<sockaddr*>(&proxy),sizeof(proxy))) return false;
    sockaddr_in local{},peer{};
    if(!endpoint(control,local) || !endpoint(control,peer,true) || peer.sin_port!=proxy.sin_port) return false;
    Flow reverse{false,loopback,loopback,UINT16(settings.port),ntohs(local.sin_port)};
    if(!client.alive() || tcpOwner(reverse)!=settings.pid) return false;
    Byte greeting[]{5,1,2};
    Byte reply[22]{};
    if(!control.transfer(greeting,sizeof(greeting),true) || !control.transfer(reply,2,false) ||
       reply[0]!=5 || reply[1]!=2) return false;
    Byte auth[38]={1,3,'z','u','i',32};
    memcpy(auth+6,settings.secret,32);
    bool sent=control.transfer(auth,sizeof(auth),true);
    SecureZeroMemory(auth,sizeof(auth));
    if(!sent || !control.transfer(reply,2,false) || reply[0]!=1 || reply[1]) return false;
    Byte req[22]={5,Byte(target?1:3),0};
    auto len=target ? encodeTarget(req+3,target->v6,target->remote,target->dst)
                    : encodeTarget(req+3,false,loopback,udpPort);
    if(!control.transfer(req,int(3+len),true) || !control.transfer(reply,4,false) ||
       reply[0]!=5 || reply[1] || reply[2] || (reply[3]!=1 && reply[3]!=4) ||
       !control.transfer(reply+4,reply[3]==1 ? 6 : 18,false)) return false;
    if(!target) {
        if(reply[3]!=1 || !boundPort) return false;
        auto host=address(reply+4,false);
        if(host!=loopback && host!=Ip{}) return false;
        *boundPort=UINT16((reply[8]<<8)|reply[9]);
        if(*boundPort<1024 || !relayOwned(*boundPort)) return false;
    }
    return true;
}
}
