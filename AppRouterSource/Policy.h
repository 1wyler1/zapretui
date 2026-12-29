#pragma once
#include <winsock2.h>
#include <windows.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>
#include <windivert.h>
#include <array>
#include <algorithm>
#include <map>
#include <mutex>
#include <string>
#include <string_view>
#include <vector>
#include <memory>
#include <utility>
#include <cstdint>

namespace router {
using Byte = unsigned char;
using Ip = std::array<Byte,16>; // Network byte order. IPv4 uses the first four bytes.
using Path = std::wstring_view;
constexpr DWORD MaxApps = 32, MaxPath = 512;
struct Settings {
    DWORD pid{}, port{};
    char secret[32]{};
    DWORD count{};
    WCHAR paths[MaxApps][MaxPath+1]{};
};
inline bool equal(Path a, Path b) {
    return a.size()==b.size() && CompareStringOrdinal(a.data(), int(a.size()), b.data(), int(b.size()), TRUE)==CSTR_EQUAL;
}
inline bool validPath(Path s) {
    if(s.size()<8 || s.size()>MaxPath || s[1]!=L':' || s[2]!=L'\\' ||
       !((s[0]>=L'a' && s[0]<=L'z') || (s[0]>=L'A' && s[0]<=L'Z')) ||
       !equal(s.substr(s.size()-4), L".exe") || s.find_first_of(L"/:*?\"<>|",2)!=Path::npos) return false;
    size_t start=3;
    for(size_t i=3;i<=s.size();++i) {
        if(i==s.size() || s[i]==L'\\') {
            if(i==start || i-start>255 || s[i-1]==L'.' || s[i-1]==L' ') return false;
            if(i<s.size()) start=i+1;
        } else if(s[i]<32 || (s[i]>=127 && s[i]<=159) || IS_LOW_SURROGATE(s[i])) return false;
        else if(IS_HIGH_SURROGATE(s[i]) && (++i==s.size() || !IS_LOW_SURROGATE(s[i]))) return false;
    }
    Path name=s.substr(start);
    if(name.size()<=4) return false;
    for(auto blocked : {L"ZapretUI.exe",L"ZapretUI.Service.exe",L"ZapretUI.AppRouter.exe",L"winws2.exe",L"xray.exe"})
        if(equal(name,blocked)) return false;
    return true;
}
inline bool matches(const Settings& s, Path image) {
    for(DWORD i=0;i<s.count;++i) if(equal(s.paths[i],image)) return true;
    return false;
}
// Fixed little-endian v1 format. No filenames are ever opened or executed.
template<typename Read> bool parse(Settings& s, Read read) {
    static_assert(sizeof(DWORD)==4 && sizeof(WCHAR)==2);
    DWORD magic=0,n=0;
    if(!read(&magic,4) || magic!=0x3155495A || !read(&s.pid,4) || s.pid<=4 ||
       !read(&s.port,4) || s.port<1024 || s.port>65535 || !read(s.secret,32) ||
       !read(&n,4) || !n || n>MaxApps) return false;
    bool any=false;
    for(char c:s.secret) {
        if(!((c>='a'&&c<='f') || (c>='0'&&c<='9'))) return false;
        any|=c!='0';
    }
    if(!any) return false;
    for(DWORD i=0;i<n;++i) {
        DWORD len=0;
        if(!read(&len,4) || len<8 || len>MaxPath || !read(s.paths[i],2*len)) return false;
        s.paths[i][len]=0;
        Path path(s.paths[i],len);
        if(!validPath(path) || matches(s,path)) return false;
        ++s.count;
    }
    return true;
}
struct Prefix {
    bool v6;
    Ip addr;
    unsigned bits;
    bool contains(bool family,const Ip& dst) const {
        if(family!=v6 || !bits || bits>(v6?128u:32u)) return false;
        unsigned n=bits/8, tail=bits%8;
        return !memcmp(addr.data(),dst.data(),n) && (!tail || !((addr[n]^dst[n]) >> (8-tail)));
    }
};
inline bool publicIP(bool v6, const Ip& a) {
    if(v6) return (a[0] & 0xE0)==0x20 && !(a[0]==0x20 && a[1]==1 && a[2]==0x0d && a[3]==0xb8);
    return a[0]>0 && a[0]<224 && a[0]!=10 && a[0]!=127 &&
           !(a[0]==100 && a[1]>=64 && a[1]<128) && !(a[0]==169 && a[1]==254) &&
           !(a[0]==172 && a[1]>=16 && a[1]<=31) && !(a[0]==192 && a[1]==168) &&
           !(a[0]==192 && a[1]==0 && (a[2]==0 || a[2]==2)) &&
           !(a[0]==198 && (a[1]==18 || a[1]==19 || (a[1]==51 && a[2]==100))) &&
           !(a[0]==203 && a[1]==0 && a[2]==113);
}
inline bool servicePort(UINT16 p) {
    switch(p) {
        case 0: case 53: case 67: case 68: case 123: case 137: case 138: case 139: case 445:
        case 500: case 546: case 547: case 853: case 1900: case 4500: case 5353: case 5355:
            return true;
        default: return false;
    }
}
// No inbound data capture. The one inbound exception protects our exclusive TCP
// listener from physical network peers. Locally reflected SYNs bypass this handle.
inline std::string filterFor(UINT16 relay) {
    return "!loopback and ((inbound and tcp.DstPort == "+std::to_string(relay)+") or "
           "(outbound and !impostor and !fragment and (tcp.SrcPort == "+std::to_string(relay)+" or "
           "((tcp or udp) and localPort != 53 and remotePort != 53 and "
           "localPort != 853 and remotePort != 853 and "
           "((ip and ip.DstAddr >= 1.0.0.0 and ip.DstAddr < 224.0.0.0 and "
           "(ip.DstAddr < 10.0.0.0 or ip.DstAddr >= 11.0.0.0) and "
           "(ip.DstAddr < 127.0.0.0 or ip.DstAddr >= 128.0.0.0) and "
           "(ip.DstAddr < 172.16.0.0 or ip.DstAddr >= 172.32.0.0) and "
           "(ip.DstAddr < 192.168.0.0 or ip.DstAddr >= 192.169.0.0)) or "
           "(ipv6 and ipv6.DstAddr >= 2000:: and ipv6.DstAddr < 4000::))))))";
}
struct Flow {
    bool v6{};
    Ip local{}, remote{};
    UINT16 src{}, dst{}; // Host byte order
    auto operator<=>(const Flow&) const = default;
};
// Lifetime is exactly one already received WinDivert batch. The next receive
// re-reads current port ownership even if no time elapsed. Nothing is cached by TTL.
struct BatchOwners {
    struct Entry { bool v6; Ip local; UINT16 port; DWORD pid; };
    std::array<Entry,64> entries;
    size_t count=0;
    template<class Resolve> DWORD lookup(const Flow& f,Resolve resolve) {
        for(size_t i=0;i<count;++i) {
            const auto& e=entries[i];
            if(f.v6==e.v6 && f.local==e.local && f.src==e.port) return e.pid;
        }
        auto pid=resolve(f);
        if(count<entries.size()) entries[count++]={f.v6,f.local,f.src,pid};
        return pid;
    }
};
inline Ip address(const void* p, bool v6) {
    Ip addr{};
    memcpy(addr.data(),p,v6 ? 16 : 4);
    return addr;
}
inline bool routeAllowed(const Flow& f,const std::vector<Prefix>& lan) {
    if(servicePort(f.src) || servicePort(f.dst) || !publicIP(f.v6,f.remote)) return false;
    for(const auto& block:lan) if(block.contains(f.v6,f.remote)) return false;
    return true;
}
inline bool sameUser(PSID a, DWORD session, PSID b, DWORD other) {
    return session && session==other && IsValidSid(a) && IsValidSid(b) && EqualSid(a,b);
}
struct Owner {
    DWORD pid{};
    void match(DWORD owner) { pid=(!pid || pid==owner) && owner ? owner : MAXDWORD; }
    DWORD get() const { return pid==MAXDWORD ? 0 : pid; }
};
}
