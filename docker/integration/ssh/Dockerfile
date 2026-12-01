# SSH server in front of the integration databases. Test credentials only: never use outside local tests.
FROM alpine:3.22

RUN apk add --no-cache openssh \
    && ssh-keygen -A \
    && adduser -D tunnel \
    && echo 'tunnel:tunnel-password' | chpasswd

COPY sshd_config /etc/ssh/sshd_config

CMD ["/usr/sbin/sshd", "-D", "-e"]
