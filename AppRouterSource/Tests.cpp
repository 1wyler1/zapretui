// No capture handles, sockets or traffic. Only filter helpers over in-memory bytes.
#include "Tcp.h"
#include "Udp.h"
#include <cstdio>
using namespace router;
#define CHECK(test) do { if(!(test)){printf("Failed line %d\n",__LINE__);return 1;} ++total; } while(false)

int main() {
    int total=0;
    std::vector<Byte> frame;
    auto append=[&](DWORD n){ auto b=reinterpret_cast<Byte*>(&n); frame.insert(frame.end(),b,b+4); };
    append(0x3155495A); append(1234); append(43765);
    frame.insert(frame.end(),32,'a');
    append(1);
    Path path=L"C:\\Музыка; тест,1\\Spotify.exe";
    append(DWORD(path.size()));
    auto p=reinterpret_cast<const Byte*>(path.data());
    frame.insert(frame.end(),p,p+path.size()*2);
    auto check=[&](size_t size,Settings& s){
        size_t at=0;
        return parse(s,[&](void* target,DWORD n) {
            if(n+at>size)return false;
            memcpy(target,frame.data()+at,n); at+=n;return true;
        });
    };
    for(size_t i=0;i<frame.size();++i){Settings shortRead; CHECK(!check(i,shortRead));}
    Settings s;
    CHECK(check(frame.size(),s));
    auto invalidFrame=[&](size_t at,Byte replacement){
        Settings bad;
        auto prior=std::exchange(frame[at],replacement);
        bool rejected=!check(frame.size(),bad);
        frame[at]=prior;
        return rejected;
    };
    CHECK(invalidFrame(0,0));       // bad magic
    CHECK(invalidFrame(11,1));      // port above 65535
    CHECK(invalidFrame(12,'*'));    // password format
    CHECK(invalidFrame(44,0));      // no paths
    CHECK(invalidFrame(44,33));     // too many paths
    CHECK(invalidFrame(51,1));      // invalid UTF16 length
    CHECK(invalidFrame(52,0));      // NUL in path
    CHECK(matches(s,L"c:\\МУЗЫКА; тест,1\\spotify.EXE"));
    CHECK(!matches(s,L"Spotify.exe"));
    CHECK(!matches(s,L"D:\\Музыка; тест,1\\Spotify.exe"));
    for(auto invalid:{L"C:\\xray.exe",L"C:\\ZapretUI.AppRouter.exe",L"\\\\host\\a.exe",L"C:\\..\\x.exe",L"C:\\a*.exe",
                      L"C:\\foo\\bin:bar.exe",L"C:\\\\.exe",L"C:/foo.exe",L"C:\\tools\\x.exe "})
        CHECK(!validPath(invalid));
    BYTE sid1[SECURITY_MAX_SID_SIZE]{},sid2[SECURITY_MAX_SID_SIZE]{};
    DWORD a=sizeof(sid1),b=sizeof(sid2);
    CHECK(CreateWellKnownSid(WinBuiltinUsersSid,nullptr,sid1,&a));
    CHECK(CreateWellKnownSid(WinBuiltinGuestsSid,nullptr,sid2,&b));
    CHECK(sameUser(sid1,1,sid1,1));
    CHECK(!sameUser(sid1,1,sid1,2));
    CHECK(!sameUser(sid1,1,sid2,1));
    CHECK(!sameUser(sid1,0,sid1,0));
    Owner o; o.match(42); o.match(43); o.match(42); CHECK(!o.get());
    constexpr UINT16 relay=55432;
    auto filter=filterFor(relay);
    const char* error=nullptr;
    UINT pos=0;
    if(!WinDivertHelperCompileFilter(filter.c_str(),WINDIVERT_LAYER_NETWORK,nullptr,0,&error,&pos)) {
        printf("Filter failed at %u: %s\n",pos,error);return 1;
    }
    for(bool v6:{false,true}) {
        Flow f{v6,{192,168,0,1},{1,1,1,1},51000,443};
        if(v6) {f.local={0x20,1,0,2};f.remote={0x26,6,0x47,0};}
        CHECK(routeAllowed(f,{}));
        CHECK(!routeAllowed(f,{{v6,f.remote,16}}));
        auto other=f;
        other.dst=8080;
        BatchOwners batch;
        DWORD ownerId=42;
        auto lookup=[&](const Flow&){return ownerId;};
        CHECK(batch.lookup(f,lookup)==42);
        ownerId=43;
        CHECK(batch.lookup(other,lookup)==42);
        CHECK(BatchOwners{}.lookup(other,lookup)==43);
        auto different=other; different.local[0]++;
        CHECK(batch.lookup(different,lookup)==43);
        Tracking table;
        UINT16 from,to;
        CHECK(table.decide(f,false,false,0,false,false,relay,from,to)==Tracking::Direct);
        CHECK(table.decide(f,false,true,0,false,false,relay,from,to)==Tracking::Direct);
        CHECK(table.decide(f,false,true,42,false,false,relay,from,to)==Tracking::Reflect);
        CHECK(to==relay);
        auto tag=from;
        CHECK(table.decide(other,false,true,42,false,false,relay,from,to)==Tracking::Reflect);
        CHECK(from!=tag);
        Tracked t;
        Flow peer=f; peer.src=tag;
        auto bad=peer; bad.remote[0]++;
        CHECK(!table.claim(bad,t));
        CHECK(table.claim(peer,t));
        CHECK(!table.claim(peer,t));
        peer.src=relay; peer.dst=tag;
        CHECK(table.decide(peer,true,false,0,false,false,relay,from,to)==Tracking::Reflect);
        CHECK(from==f.dst && to==f.src);
        CHECK(table.decide(f,false,true,0,false,false,relay,from,to)==Tracking::Direct);
        CHECK(table.decide(peer,true,false,0,false,false,relay,from,to)==Tracking::Drop);
        Byte payload[32]{};
        size_t len=3+encodeTarget(payload+3,v6,f.remote,f.dst), off=0;
        CHECK(decodeUdp(payload,len,other,off) && off==len && other==f);
        CHECK(!decodeUdp(payload,len-1,other,off));
        payload[2]=1;
        CHECK(!decodeUdp(payload,len,other,off));
        Byte packet[128]{};
        WINDIVERT_ADDRESS addr{}; addr.IPv6=v6;addr.Outbound=1;
        auto eval=[&](UINT16 port){
            auto reply=f;
            std::swap(reply.local,reply.remote);
            reply.src=port;reply.dst=f.src;
            auto size=udpReply(packet,sizeof(packet),reply,payload,sizeof(payload));
            return WinDivertHelperEvalFilter(filter.c_str(),packet,UINT(size),&addr);
        };
        CHECK(eval(443));CHECK(!eval(53));CHECK(!eval(853));
        addr.Loopback=1;CHECK(!eval(443));
        addr.Loopback=0;addr.Outbound=0;CHECK(!eval(443));
        addr.Outbound=1;addr.Impostor=1;CHECK(!eval(443));
        addr.Impostor=0;
        auto synth=[&](UINT16 src,UINT16 dst){
            memset(packet,0,sizeof(packet));
            const UINT tcpLen=sizeof(WINDIVERT_TCPHDR);
            const UINT head=v6?sizeof(WINDIVERT_IPV6HDR):sizeof(WINDIVERT_IPHDR);
            if(v6) {
                auto ip=reinterpret_cast<PWINDIVERT_IPV6HDR>(packet);
                ip->Version=6;ip->NextHdr=IPPROTO_TCP;ip->Length=htons(tcpLen);
                memcpy(ip->SrcAddr,f.local.data(),16);memcpy(ip->DstAddr,f.remote.data(),16);
            } else {
                auto ip=reinterpret_cast<PWINDIVERT_IPHDR>(packet);
                ip->Version=4;ip->Protocol=IPPROTO_TCP;ip->HdrLength=5;ip->Length=htons(UINT16(head+tcpLen));
                memcpy(&ip->SrcAddr,f.local.data(),4);memcpy(&ip->DstAddr,f.remote.data(),4);
            }
            auto tcp=reinterpret_cast<PWINDIVERT_TCPHDR>(packet+head);
            tcp->HdrLength=5; tcp->Syn=1;tcp->SrcPort=htons(src);tcp->DstPort=htons(dst);
            return WinDivertHelperEvalFilter(filter.c_str(),packet,head+tcpLen,&addr);
        };
        CHECK(synth(f.src,f.dst));
        CHECK(!synth(f.src,53));
        CHECK(synth(relay,12345));
        addr.Outbound=0;
        CHECK(!synth(f.dst,f.src));    // unrelated inbound traffic is not handled
        CHECK(synth(f.src,relay));     // physical inbound to relay must be discarded
        addr.Loopback=1; CHECK(!synth(f.src,relay));
        Byte two[256]{};
        auto size=udpReply(two,sizeof(two),f,payload,sizeof(payload));
        memcpy(two+size,two,size);
        UINT remaining=0;
        CHECK(WinDivertHelperParsePacket(two,UINT(2*size),nullptr,nullptr,nullptr,nullptr,nullptr,nullptr,
                                        nullptr,nullptr,nullptr,nullptr,&remaining));
        CHECK(remaining==size);
    }
    printf("Offline router checks passed: %d\n",total);
    return 0;
}
