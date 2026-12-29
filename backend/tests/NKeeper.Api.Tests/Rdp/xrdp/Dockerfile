# A minimal xrdp server for integration tests: TLS with a fresh self-signed certificate, no NLA
# (xrdp doesn't support it), and an xterm session for user rdpuser. fuse3 lets the session mount
# the client's drives, in ~/thinclient_drives.
FROM alpine:3.22
RUN apk add --no-cache xrdp xorgxrdp xorg-server xterm dbus openssl fuse3 \
 && adduser -D -s /bin/sh rdpuser \
 && echo 'rdpuser:Rdp-Test-Passw0rd' | chpasswd \
 && printf '#!/bin/sh\nexec xterm\n' > /etc/xrdp/startwm.sh && chmod +x /etc/xrdp/startwm.sh \
 && xrdp-keygen xrdp auto
# Drives are mounted per user, and a disconnected session keeps its mount: the drive test signs in as its own user.
RUN adduser -D -s /bin/sh driveuser && echo 'driveuser:Rdp-Test-Passw0rd' | chpasswd
COPY entrypoint.sh /entrypoint.sh
RUN chmod +x /entrypoint.sh
ENTRYPOINT ["/entrypoint.sh"]
