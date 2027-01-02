#!/bin/sh
# Regression test: a disk file transfer (-F) must transmit the file
# contents even when zerocopy (-Z) is requested.  The sendfile() path
# reads from the temporary stream-buffer file, so combining -F with
# -Z used to send the random buffer contents instead of the file
# while still reporting 100% of the file sent.
set -eu

dir=$(mktemp -d)
trap 'rm -rf "$dir"; kill $server_pid 2>/dev/null || true' EXIT INT TERM
port=$((20000 + $$ % 20000))

# 5,000,000 bytes in 100,000-byte blocks: many blocks, so a sender
# that re-sends the first block instead of the file is caught by cmp.
head -c 5000000 /dev/urandom > "$dir/in.bin"

./iperf3 -s -p "$port" -1 -F "$dir/out.bin" > "$dir/server.log" 2>&1 &
server_pid=$!
sleep 1
./iperf3 -c 127.0.0.1 -p "$port" -F "$dir/in.bin" --zerocopy -l 100000 \
    > "$dir/client.log" 2>&1
wait $server_pid

cmp "$dir/in.bin" "$dir/out.bin"
echo "diskfile zerocopy test passed"
