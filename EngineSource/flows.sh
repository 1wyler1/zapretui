set -eu
export PATH=/usr/bin:/bin

for root in src; do
 n="$root/nfq2"
 out=$(basename "$root")
 gcc -Os -std=gnu99 -flto=auto -ffunction-sections -fdata-sections -Wl,--gc-sections -Wno-address-of-packed-member -DLUAJIT -I"$n" -I"$n/windows" -Iluabuild/src flows.c "$n"/{conntrack,packet_queue,helpers,darkmagic}.c luabuild/src/libluajit.a -o "$out-test.exe"
done
for i in 1 2 3; do ./src-test.exe; done