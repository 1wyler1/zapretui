#define _GNU_SOURCE
#include "conntrack.h"
#include "params.h"
#include "lua.h"
#include <assert.h>
#include <stdio.h>
#include <time.h>
struct params_s params;
static double cpu(void){struct timespec t;assert(!clock_gettime(CLOCK_PROCESS_CPUTIME_ID,&t));return t.tv_sec*1000.+t.tv_nsec/1e6;}
int main(int argc,char **argv){
 params.L=luaL_newstate();assert(params.L);
 t_conntrack pool;ConntrackPoolInit(&pool,0,60,300,60,60);
 struct ip ip={0};struct ip6_hdr ip6={0};struct udphdr u={0};struct tcphdr tcp={0};
 struct dissect d={.udp=&u,.ip=&ip,.len_payload=500};
 ip.ip_src.s_addr=1;ip.ip_dst.s_addr=2;ip6.ip6_src.s6_addr[15]=1;ip6.ip6_dst.s6_addr[15]=2;
 t_ctrack *t,*a,*b;bool rev;
 u.uh_sport=1;u.uh_dport=2;
 assert(ConntrackPoolFeed(&pool,&d,&a,&rev)&&!rev);
 d.ip=NULL;d.ip6=&ip6;
 assert(ConntrackPoolFeed(&pool,&d,&b,&rev)&&!rev&&a!=b);
 assert(ConntrackPoolDrop(&pool,&d));assert(!ConntrackPoolDoubleSearch(&pool,&d,&t,&rev));
 assert(ConntrackPoolFeed(&pool,&d,&b,&rev)&&!rev);
 b->b_cutoff=true;ConntrackPoolPurge(&pool);assert(!ConntrackPoolDoubleSearch(&pool,&d,&t,&rev));
 d.ip=&ip;d.ip6=NULL;assert(ConntrackPoolFeed(&pool,&d,&t,&rev)&&t==a);
 d.udp=NULL;d.tcp=&tcp;tcp.th_off=5;tcp.th_sport=1;tcp.th_dport=2;tcp.th_flags=TH_SYN;
 assert(ConntrackPoolFeed(&pool,&d,&b,&rev)&&b!=a&&!rev);
 tcp.th_flags=TH_ACK;assert(ConntrackPoolFeed(&pool,&d,&t,&rev)&&t==b&&t->pos.state==ESTABLISHED);
 tcp.th_flags=TH_FIN;assert(ConntrackPoolFeed(&pool,&d,&t,&rev)&&t->pos.state==FIN);
 tcp.th_flags=TH_SYN;assert(ConntrackPoolFeed(&pool,&d,&t,&rev)&&t->pos.state==SYN);
 ConntrackPoolDestroy(&pool);
 d.tcp=NULL;d.udp=&u;
 t_ctrack *flows[256];
 for(int i=0;i<256;i++){u.uh_sport=100+i;assert(ConntrackPoolFeed(&pool,&d,&flows[i],&rev)&&!rev);}
 for(int k=0;k<4;k++){
 double s=cpu();
 for(int j=0;j<2000000;j++){
 int i=k==3?(j&255):k==2?((j>>4)&255):0;
 int r=k==0?0:(j&1);
 ip.ip_src.s_addr=1+r;ip.ip_dst.s_addr=2-r;u.uh_sport=r?2:100+i;u.uh_dport=r?100+i:2;
 assert(ConntrackPoolFeed(&pool,&d,&t,&rev)&&rev==r&&t==flows[i]);
 }
 printf("%d %.2f ms CPU\n",k,cpu()-s);
 }
 ConntrackPoolDestroy(&pool);lua_close(params.L);puts("PASS");
}

