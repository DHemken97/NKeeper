#!/bin/sh
# NKeeper's HTTPS for nginx, shared by the frontend container and native Linux installs.
#
#   nkeeper-tls.sh certificate DIR NAME...
#       Makes sure DIR holds a certificate for NAME... (host names, IP addresses, or *.domain
#       wildcards). Your own certificate, DIR/custom.crt + DIR/custom.key, is always used when
#       present. Otherwise NKeeper keeps a private CA (DIR/ca.crt, to install on client machines)
#       and issues DIR/server.crt from it, renewed when the names change or it nears expiry.
#       Every host name also gets *.web.<name>, for web sessions (nkw-<id>.web.<name>).
#       The CA is name-constrained to those names (and their subdomains) and to the address
#       ranges they're in, so its key can't sign certificates for any other site. When the names
#       move outside what the CA allows, a new CA is made (and must be installed on clients again).
#
#   nkeeper-tls.sh config TEMPLATE OUTPUT DIR HTTPS_LISTEN REDIRECT_LISTEN PUBLIC_HTTPS_PORT ROOT SERVER_NAMES
#       Writes nginx's HTTPS server config from tls.conf.template, using DIR's certificate.
set -eu

is_ip() {
    case "$1" in
        *:*) return 0 ;;
        *[!0-9.]*) return 1 ;;
        *.*.*.*) return 0 ;;
        *) return 1 ;;
    esac
}

certificate() {
    dir=$1
    shift
    mkdir -p "$dir"
    if [ -s "$dir/custom.crt" ] && [ -s "$dir/custom.key" ]; then
        return 0
    fi

    san=""
    first=""
    for name in localhost 127.0.0.1 "$@"; do
        [ -n "$name" ] || continue
        if is_ip "$name"; then
            entry="IP:$name"
        else
            entry="DNS:$name"
            case "$name" in
                \*.*) ;;
                *) entry="$entry,DNS:*.web.$name" ;;
            esac
            [ -n "$first" ] || [ "$name" = localhost ] || first=$name
        fi
        case ",$san," in
            *",$entry,"*) ;;
            *) san="${san:+$san,}$entry" ;;
        esac
    done
    first=${first:-localhost}

    umask 077
    if [ ! -s "$dir/ca.key" ] || [ ! -s "$dir/ca.crt" ]; then
        new_ca "$dir" "$first" "$@"
    elif ! openssl x509 -noout -ext nameConstraints -in "$dir/ca.crt" 2>/dev/null | grep -q 'Permitted'; then
        echo "nkeeper-tls: warning: the private CA ($dir/ca.crt) has no name constraints, so its key could sign a certificate for any site that clients trusting it would accept. Delete $dir/ca.crt and $dir/ca.key (or run scripts/setup.sh --new-ca) to replace it, then install the new ca.crt on clients." >&2
    fi

    if [ -s "$dir/server.crt" ] && [ "$(cat "$dir/server.names" 2>/dev/null)" = "$san" ] &&
        openssl x509 -checkend 2592000 -noout -in "$dir/server.crt" >/dev/null 2>&1 &&
        openssl verify -CAfile "$dir/ca.crt" "$dir/server.crt" >/dev/null 2>&1; then
        return 0
    fi

    issue "$dir" "$first" "$san"
    # A name outside the CA's constraints (a new domain, or a public address): clients would refuse
    # the certificate, so make a CA that covers the names now in use.
    if ! openssl verify -CAfile "$dir/ca.crt" "$dir/server.crt" >/dev/null 2>&1; then
        new_ca "$dir" "$first" "$@"
        issue "$dir" "$first" "$san"
    fi
}

# issue DIR FIRST SAN: a server certificate for SAN from DIR's CA.
issue() {
    dir=$1 first=$2 san=$3
    printf 'subjectAltName=%s\nbasicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature\nextendedKeyUsage=serverAuth\n' "$san" >"$dir/server.ext"
    openssl req -new -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -sha256 \
        -keyout "$dir/server.key" -out "$dir/server.csr" -subj "/O=NKeeper/CN=$first" 2>/dev/null
    # 825 days: the longest browsers accept for certificates from a private CA.
    openssl x509 -req -sha256 -days 825 -in "$dir/server.csr" -CA "$dir/ca.crt" -CAkey "$dir/ca.key" \
        -set_serial "0x$(openssl rand -hex 16)" -extfile "$dir/server.ext" -out "$dir/server.crt" 2>/dev/null
    rm -f "$dir/server.csr" "$dir/server.ext"
    printf '%s' "$san" >"$dir/server.names"
    chmod 644 "$dir/ca.crt" "$dir/server.crt"
    echo "nkeeper-tls: issued a certificate for $san"
}

# new_ca DIR FIRST NAME...: a private CA that may only sign for NAME... (see constraints).
new_ca() {
    dir=$1 first=$2
    shift 2
    had_ca=false
    [ -s "$dir/ca.crt" ] && had_ca=true
    openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -sha256 -days 3650 \
        -keyout "$dir/ca.key" -out "$dir/ca.crt" -subj "/O=NKeeper/CN=NKeeper private CA ($first)" \
        -addext "basicConstraints=critical,CA:TRUE,pathlen:0" \
        -addext "keyUsage=critical,keyCertSign,cRLSign" \
        -addext "nameConstraints=critical,$(constraints "$@")" 2>/dev/null
    chmod 644 "$dir/ca.crt"
    rm -f "$dir/server.crt"
    if $had_ca; then
        echo "nkeeper-tls: made a new private CA: install the new $dir/ca.crt on client machines (and remove the old one)." >&2
    fi
}

# constraints NAME...: the CA's permitted subtrees. A host name permits itself and its subdomains
# (so *.web.<name> too); an address permits its private range (so a new DHCP lease keeps working),
# or only itself when it's public.
constraints() {
    out="permitted;DNS:localhost,permitted;IP:127.0.0.0/255.0.0.0,permitted;IP:::1/$V6_HOST"
    for name in "$@"; do
        [ -n "$name" ] || continue
        if is_ip "$name"; then
            entry="IP:$(ip_range "$name")"
        else
            entry="DNS:${name#\*.}"
        fi
        case ",$out," in
            *",permitted;$entry,"*) ;;
            *) out="$out,permitted;$entry" ;;
        esac
    done
    printf '%s' "$out"
}

V6_HOST=ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff

# ip_range ADDRESS: the private range ADDRESS is in, as address/mask, or ADDRESS alone.
ip_range() {
    case "$1" in
        10.*) echo 10.0.0.0/255.0.0.0 ;;
        172.1[6-9].*|172.2[0-9].*|172.3[01].*) echo 172.16.0.0/255.240.0.0 ;;
        192.168.*) echo 192.168.0.0/255.255.0.0 ;;
        100.6[4-9].*|100.[7-9][0-9].*|100.1[01][0-9].*|100.12[0-7].*) echo 100.64.0.0/255.192.0.0 ;;
        169.254.*) echo 169.254.0.0/255.255.0.0 ;;
        127.*) echo 127.0.0.0/255.0.0.0 ;;
        [Ff][CcDd]*:*) echo fc00::/fe00:: ;;
        [Ff][Ee][89AaBb]*:*) echo fe80::/ffc0:: ;;
        *:*) echo "$1/$V6_HOST" ;;
        *) echo "$1/255.255.255.255" ;;
    esac
}

config() {
    template=$1 output=$2 dir=$3 https_listen=$4 redirect_listen=$5 public_port=$6 root=$7 names=$8
    if [ -s "$dir/custom.crt" ] && [ -s "$dir/custom.key" ]; then
        cert="$dir/custom.crt" key="$dir/custom.key"
    else
        cert="$dir/server.crt" key="$dir/server.key"
    fi
    suffix=""
    [ "$public_port" = 443 ] || suffix=":$public_port"
    sed -e "s|@HTTPS_LISTEN@|$(sed_value "$https_listen")|g" -e "s|@REDIRECT_LISTEN@|$(sed_value "$redirect_listen")|g" \
        -e "s|@HTTPS_PORT_SUFFIX@|$suffix|g" -e "s|@ROOT@|$(sed_value "$root")|g" -e "s|@CERT@|$(sed_value "$cert")|g" \
        -e "s|@KEY@|$(sed_value "$key")|g" -e "s|@SERVER_NAMES@|$(sed_value "$names")|g" "$template" >"$output"
}

# Escapes a value for the replacement side of sed's s|...|...|.
sed_value() { printf '%s' "$1" | sed -e 's/[\\|&]/\\&/g'; }

command=${1:-}
[ $# -gt 0 ] && shift
case "$command" in
    certificate) certificate "$@" ;;
    config) config "$@" ;;
    *) echo "usage: nkeeper-tls.sh certificate DIR NAME... | config TEMPLATE OUTPUT DIR HTTPS_LISTEN REDIRECT_LISTEN PUBLIC_HTTPS_PORT ROOT SERVER_NAMES" >&2; exit 2 ;;
esac
