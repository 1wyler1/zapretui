#pragma once
#include "Policy.h"

namespace router {
struct Handle {
    HANDLE value{};
    ~Handle() { if(value && value!=INVALID_HANDLE_VALUE) CloseHandle(value); }
    Handle(const Handle&)=delete;
    Handle& operator=(const Handle&)=delete;
    explicit Handle(HANDLE h=nullptr):value(h) {}
    bool alive() const { return value && WaitForSingleObject(value,0)==WAIT_TIMEOUT; }
};
struct Identity {
    alignas(TOKEN_USER) BYTE user[sizeof(TOKEN_USER)+SECURITY_MAX_SID_SIZE]{};
    DWORD session{};
    PSID sid() { return reinterpret_cast<TOKEN_USER*>(user)->User.Sid; }
    bool read(HANDLE process) {
        Handle token;
        DWORD n=0;
        return OpenProcessToken(process,TOKEN_QUERY,&token.value) &&
               GetTokenInformation(token.value,TokenUser,user,sizeof(user),&n) &&
               GetTokenInformation(token.value,TokenSessionId,&session,sizeof(session),&n) &&
               session && IsValidSid(sid());
    }
};
static Settings settings;
static Identity owner;
static Handle client;
static constexpr DWORD access=PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE;
static bool verifyClient() {
    client.value=OpenProcess(access,FALSE,settings.pid);
    WCHAR image[32768];
    DWORD size=DWORD(std::size(image));
    if(!client.alive() || !owner.read(client.value) || !QueryFullProcessImageNameW(client.value,0,image,&size)) return false;
    auto path=Path(image,size);
    return path.size()>9 && equal(path.substr(path.size()-9),L"\\xray.exe");
}
static bool selected(DWORD pid) {
    if(pid<=4 || pid==settings.pid || pid==GetCurrentProcessId()) return false;
    // Keep a live handle. Never authorize a new process from a cached numeric PID alone.
    static thread_local std::map<DWORD,std::unique_ptr<Handle>> cache;
    auto it=cache.find(pid);
    if(it!=cache.end()) {
        if(it->second->alive()) return true;
        cache.erase(it);
    }
    auto proc=std::make_unique<Handle>(OpenProcess(access,FALSE,pid));
    WCHAR image[MaxPath+2];
    DWORD size=DWORD(std::size(image));
    Identity who;
    if(!proc->alive() || !QueryFullProcessImageNameW(proc->value,0,image,&size) ||
       !matches(settings,Path(image,size)) || !who.read(proc->value) ||
       !sameUser(owner.sid(),owner.session,who.sid(),who.session) || !proc->alive()) return false;
    if(cache.size()>=256) cache.clear();
    cache.emplace(pid,std::move(proc));
    return true;
}
static bool readLan(std::vector<Prefix>& lan) {
    ULONG bytes=16384;
    std::vector<Byte> buf;
    for(int tries=0; tries<4 && bytes<=4*1024*1024; ++tries) {
        buf.resize(bytes);
        auto adapters=reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data());
        ULONG r=GetAdaptersAddresses(AF_UNSPEC,GAA_FLAG_SKIP_ANYCAST|GAA_FLAG_SKIP_MULTICAST|
            GAA_FLAG_SKIP_DNS_SERVER|GAA_FLAG_SKIP_FRIENDLY_NAME,nullptr,adapters,&bytes);
        if(r==ERROR_BUFFER_OVERFLOW) continue;
        if(r!=NO_ERROR) return false;
        for(auto nic=adapters;nic;nic=nic->Next) {
            if(nic->OperStatus!=IfOperStatusUp) continue;
            for(auto a=nic->FirstUnicastAddress;a;a=a->Next) {
                auto p=a->Address.lpSockaddr;
                if(!p) continue;
                if(p->sa_family==AF_INET)
                    lan.push_back({false,address(&reinterpret_cast<sockaddr_in*>(p)->sin_addr,false),a->OnLinkPrefixLength});
                if(p->sa_family==AF_INET6)
                    lan.push_back({true,address(&reinterpret_cast<sockaddr_in6*>(p)->sin6_addr,true),a->OnLinkPrefixLength});
            }
        }
        return !lan.empty();
    }
    return false;
}
template<class T,class Fn>
static bool table(bool v6, bool udp, Fn visit) {
    static thread_local std::vector<Byte> buffer(32768);
    ULONG af=v6 ? AF_INET6 : AF_INET;
    for(int i=0;i<4;++i) {
        DWORD n=DWORD(buffer.size());
        DWORD code=udp ? GetExtendedUdpTable(buffer.data(),&n,FALSE,af,UDP_TABLE_OWNER_PID,0)
                       : GetExtendedTcpTable(buffer.data(),&n,FALSE,af,TCP_TABLE_OWNER_PID_ALL,0);
        if(code==ERROR_INSUFFICIENT_BUFFER && n<16*1024*1024) {buffer.resize(n); continue;}
        if(code!=NO_ERROR) return false;
        auto rows=reinterpret_cast<T*>(buffer.data());
        for(DWORD j=0;j<rows->dwNumEntries;++j) visit(rows->table[j]);
        return true;
    }
    return false;
}
// Use exact TCP tuples, never infer the process from a shared local port.
// An ambiguous or missing UDP owner cannot trigger proxying.
static DWORD tcpOwner(const Flow& f,bool listener=false) {
    Owner result;
    auto accept=[&](DWORD state, DWORD pid, const void* src, DWORD sp, const void* dst, DWORD dp) {
        if(UINT16(sp)!=htons(f.src) || address(src,f.v6)!=f.local) return;
        if(listener ? state==MIB_TCP_STATE_LISTEN :
            ((state==MIB_TCP_STATE_SYN_SENT || state==MIB_TCP_STATE_ESTAB) &&
             UINT16(dp)==htons(f.dst) && address(dst,f.v6)==f.remote)) result.match(pid);
    };
    if(f.v6)
        table<MIB_TCP6TABLE_OWNER_PID>(true,false,[&](auto& t){
            accept(t.dwState,t.dwOwningPid,t.ucLocalAddr,t.dwLocalPort,t.ucRemoteAddr,t.dwRemotePort);
        });
    else
        table<MIB_TCPTABLE_OWNER_PID>(false,false,[&](auto& t){
            accept(t.dwState,t.dwOwningPid,&t.dwLocalAddr,t.dwLocalPort,&t.dwRemoteAddr,t.dwRemotePort);
        });
    return result.get();
}
static DWORD udpOwner(const Flow& f,bool exact=false) {
    Owner result;
    auto accept=[&](DWORD pid,const void* src,DWORD sp) {
        if(UINT16(sp)!=htons(f.src)) return;
        Ip bound=address(src,f.v6);
        if(bound==f.local || bound==Ip{}) result.match((exact && bound!=f.local)?MAXDWORD:pid);
    };
    if(f.v6)
        table<MIB_UDP6TABLE_OWNER_PID>(true,true,[&](auto& t){
            accept(t.dwOwningPid,t.ucLocalAddr,t.dwLocalPort);
        });
    else
        table<MIB_UDPTABLE_OWNER_PID>(false,true,[&](auto& t){
            accept(t.dwOwningPid,&t.dwLocalAddr,t.dwLocalPort);
        });
    return result.get();
}
constexpr Ip loopback{127,0,0,1};
static bool listenersOwned() {
    Flow f{false,loopback,{},UINT16(settings.port),0};
    return client.alive() && tcpOwner(f,true)==settings.pid;
}
static bool relayOwned(UINT16 port) {
    return client.alive() && udpOwner({false,loopback,{},port,0},true)==settings.pid;
}
}
