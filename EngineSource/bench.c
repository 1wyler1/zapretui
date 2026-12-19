#include "helpers.h"
#include <assert.h>
#include <string.h>
#include <unistd.h>
static double ms(void){struct timespec t;clock_gettime(CLOCK_MONOTONIC,&t);return 1000.*t.tv_sec+t.tv_nsec/1e6;}
int main(void){
 const char *path="test-list.tmp"; FILE *f=fopen(path,"w");assert(f);fputs("a",f);fclose(f);
 file_mod_sig s={0},n;bool changed;
 assert(list_needs_reload(path,&s,&n,&changed)&&changed);s=n;
 f=fopen(path,"a");assert(f);fputs("bc",f);fclose(f);
 assert(list_needs_reload(path,&s,&n,&changed)&&!changed);
 usleep(220000);assert(list_needs_reload(path,&s,&n,&changed)&&changed&&n.size==3);
 assert(list_needs_reload(path,&s,&n,&changed)&&changed);s=n;
 FILE_MOD_RESET(&s);assert(list_needs_reload(path,&s,&n,&changed)&&changed);s=n;
 for(int k=0;k<3;k++){
 double start=ms();for(int i=0;i<20000;i++){assert(file_mod_signature(path,&n));assert(FILE_MOD_COMPARE(&s,&n));}
 double mid=ms();for(int i=0;i<20000;i++)assert(list_needs_reload(path,&s,&n,&changed)&&!changed);
 printf("20000 checks: baseline %.3f ms, cached %.3f ms\n",mid-start,ms()-mid);}
 unlink(path);FILE_MOD_RESET(&s);assert(!list_needs_reload(path,&s,&n,&changed));
 f=fopen(path,"w");assert(f);fputs("ok",f);fclose(f);
 assert(list_needs_reload(path,&s,&n,&changed)&&changed);unlink(path);puts("PASS");
}
