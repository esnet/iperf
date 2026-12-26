#!/bin/bash
#
# This is a set of commands to run and verify they work before doing a new release.
# Eventually they should also use the -J flag to generate JSON output, and a program should
# be written to check the output.
# Be sure to test both client and server on Linux, BSD, and OSX
#
# Exits with 1 if the answer to one of the logins is not the expected one.
#

#
set -x

binary=./src/iperf3
output=/tmp/iperf3_auth_tmp.txt
client_output=/tmp/iperf3_auth_client_tmp.txt
# Not the default port, where a server from an earlier test may still be shutting down
port=5202
failed=0

# Generate keys and authorized user file

#sudo apt-get install libssl-dev
openssl genrsa -out private.pem 2048
openssl rsa -in private.pem -outform PEM -pubout -out public.pem

#user,sha256(pwd)
S_USER=mario S_PASSWD=luigi
echo $U_USER
SHA=$(echo -n "{$S_USER}$S_PASSWD" | sha256sum | awk '{ print $1 }')
echo ${S_USER},${SHA} > authorized-user.txt
cat authorized-user.txt

# Run Server

${binary} -s -p ${port} --forceflush --rsa-private-key-path=./private.pem  --authorized-user=./authorized-user.txt &> ${output} &
server_pid=$!

# Run Client

# usage: check_login <number of the login> <password> <text expected from the client>
check_login() {
    # The server opens its port again for every test: wait until it listens
    for i in 1 2 3 4 5 6 7 8 9 10; do
        grep -q "(test #$1)" ${output} && break
        sleep 1
    done
    IPERF3_PASSWORD="$2" ${binary} -c localhost -p ${port} --rsa-public-key-path=./public.pem --username=${S_USER} 2>&1 | tee ${client_output}
    if ! grep -q "$3" ${client_output}; then
        echo "FAILED: login $1: the client did not print \"$3\""
        failed=1
    fi
}

check_login 1 "${S_PASSWD}" "iperf Done"
check_login 2 "very incorrect" "test authorization failed"
check_login 3 "very,very,very, incorrect, and really, really, really, really, really long. Just to check." "test authorization failed"
check_login 4 "${S_PASSWD}" "iperf Done"

kill ${server_pid}
wait ${server_pid}

cat ${output}
if [ "$(grep -c "test authorization failed" ${output})" -ne 2 ]; then
    echo "FAILED: the server did not print \"test authorization failed\" twice"
    failed=1
fi
rm ${output} ${client_output}

exit ${failed}
