set -eu
export PATH=/usr/bin:/bin
if [ ! -f luabuild/src/libluajit.a ]; then
make -j4 -C luabuild BUILDMODE=static XCFLAGS="-DLUAJIT_USE_SYSMALLOC -DLUAJIT_DISABLE_FFI -ffat-lto-objects" TARGET_CFLAGS="-Os -ffunction-sections -fdata-sections" TARGET_LDFLAGS="-Wl,--gc-sections"
fi
export CFLAGS="-DZAPRET_GH_VER=v1.0.7-ZapretUI.2 -DZAPRET_GH_HASH=038c97e5819df10f8e8c22a2f1fffe57f2f7379b"
make -j4 -C src/nfq2 cygwin64 LUA_CFLAGS=-I../../luabuild/src LUA_LIB=../../luabuild/src/libluajit.a
test -s src/nfq2/winws2.exe
