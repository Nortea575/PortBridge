"""Local-only test fixture: python loopback.py <temporary-directory>/fixture.json.
Install asyncssh, pyftpdlib and pyOpenSSL into an isolated Python environment.
Create fixture.stop beside fixture.json to shut down and remove the temporary data.
"""

import asyncio
import datetime as dt
import hashlib
import ipaddress
import json
import os
import secrets
import sys
import tempfile
import threading
from pathlib import Path

import asyncssh
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler, TLS_FTPHandler
from pyftpdlib.ioloop import IOLoop
from pyftpdlib.servers import FTPServer

ADDRESS = "127.0.0.1"


async def command(process, text):
    if text.startswith("exit "):
        process.stdout.write("out\n")
        process.stderr.write("err\n")
        process.exit(int(text[5:]))
    elif text == "utf8":
        process.stdout.write("中文输出\n")
        process.exit(0)
    elif text.startswith("sleep "):
        await asyncio.sleep(float(text[6:]))
        process.stdout.write("awake\n")
        process.exit(0)
    else:
        process.stdout.write(text + "\n")
        process.exit(0)


async def terminal(process):
    if process.command is not None:
        await command(process, process.command)
        return
    process.stdout.write("ready\r\n$ ")
    line = ""
    while True:
        try:
            text = await process.stdin.read(4096)
        except asyncssh.TerminalSizeChanged:
            continue
        if not text:
            break
        for char in text:
            if char == "\x03":
                line = ""
                process.stdout.write("^C\r\n$ ")
            elif char in "\b\x7f":
                if line:
                    line = line[:-1]
                    process.stdout.write("\b \b")
            elif char in "\r\n":
                process.stdout.write("\r\n")
                if line == "exit":
                    process.exit(0)
                    return
                if line == "stty size":
                    width, height, *_ = process.get_terminal_size()
                    output = f"{height} {width}"
                elif line == "full":
                    output = "\x1b[?1049h\x1b[2J\x1b[H全屏测试\x1b[?1049l"
                elif line == "flood":
                    output = "stream 0123456789 中文\r\n" * 25000 + "stream-end"
                else:
                    output = line.removeprefix("echo ")
                process.stdout.write(output + "\r\n$ ")
                line = ""
            else:
                line += char
                process.stdout.write(char)
    process.exit(0)


async def http(reader, writer):
    await reader.readuntil(b"\r\n\r\n")
    writer.write(b"HTTP/1.1 200 OK\r\nContent-Length: 13\r\nConnection: close\r\n\r\nPORTBRIDGE_OK")
    await writer.drain()
    writer.close()


class IsolatedSftp(asyncssh.SFTPServer):
    async def scandir(self, path):
        mixed = path.rstrip(b"/") == "/兼容性".encode()
        if mixed:
            # A Unix filename which cannot be created on the Windows fixture host.
            yield asyncssh.SFTPName(filename=b"bad\\name.txt",
                                    attrs=asyncssh.SFTPAttrs(permissions=0o100644, size=1))
        async for item in super().scandir(path):
            if mixed and item.filename == "正常.txt".encode():
                item.attrs.permissions = 0o100640
                item.attrs.uid, item.attrs.gid = 1001, 1000
            yield item

    async def read(self, file_obj, offset, size):
        if Path(os.fsdecode(file_obj.name)).name == "慢速传输.bin":
            await asyncio.sleep(0.08)
        return super().read(file_obj, offset, size)

    def symlink(self, oldpath, newpath):
        raise asyncssh.SFTPPermissionDenied("No symbolic links in test data")

    def link(self, oldpath, newpath):
        raise asyncssh.SFTPPermissionDenied("No links in test data")


async def serve(info, folder):
    user, secret = "portbridge", secrets.token_hex(12)
    host_key = asyncssh.generate_private_key("ssh-ed25519")
    client_key = asyncssh.generate_private_key("ssh-ed25519")
    key_path = folder / "test_key"
    client_key.write_private_key(key_path)
    root = folder / "storage"
    root.mkdir()
    (root / "网站资源").mkdir()
    (root / "数据").mkdir()
    (root / "兼容性").mkdir()
    (root / "兼容性" / "正常.txt").write_bytes(b"ok")
    (root / "网站资源" / "index.html").write_text("<h1>PortBridge</h1>", encoding="utf-8")
    (root / "数据" / "访问记录.csv").write_text("来源,状态\n127.0.0.1,200\n", encoding="utf-8")
    (root / "连接验证.txt").write_text("PortBridge", encoding="utf-8")
    with (root / "慢速传输.bin").open("wb") as slow:
        slow.truncate(16 * 1024 * 1024)
    web = await asyncio.start_server(http, ADDRESS, 0)
    http_port = web.sockets[0].getsockname()[1]

    class Server(asyncssh.SSHServer):
        username = user

        def password_auth_supported(self):
            return True

        def public_key_auth_supported(self):
            return True

        def validate_password(self, username, password):
            return username == self.username and password == secret

        def validate_public_key(self, username, key):
            return username == self.username and key == client_key.convert_to_public()

        def connection_requested(self, dest_host, dest_port, orig_host, orig_port):
            return dest_host == ADDRESS and dest_port == http_port

    ssh = await asyncssh.create_server(
        Server, ADDRESS, 0, server_host_keys=[host_key], process_factory=terminal,
        sftp_factory=lambda chan: IsolatedSftp(chan, chroot=root), line_editor=False)

    class SftpOnlyServer(Server):
        username = "files-only"

    # With only an SFTP factory, AsyncSSH explicitly rejects shell and exec channel requests.
    sftp_only = await asyncssh.create_server(
        SftpOnlyServer, ADDRESS, 0, server_host_keys=[host_key],
        sftp_factory=lambda chan: IsolatedSftp(chan, chroot=root))

    tls_key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    now = dt.datetime.now(dt.timezone.utc)
    subject = x509.Name([x509.NameAttribute(x509.NameOID.COMMON_NAME, ADDRESS)])

    def issue_certificate(path, expires):
        certificate = (
            x509.CertificateBuilder().subject_name(subject).issuer_name(subject)
            .serial_number(x509.random_serial_number()).public_key(tls_key.public_key())
            .not_valid_before(now - dt.timedelta(days=2)).not_valid_after(expires)
            .add_extension(x509.SubjectAlternativeName([x509.IPAddress(ipaddress.ip_address(ADDRESS))]), False)
            .sign(tls_key, hashes.SHA256()))
        path.write_bytes(certificate.public_bytes(serialization.Encoding.PEM) + tls_key.private_bytes(
            serialization.Encoding.PEM, serialization.PrivateFormat.PKCS8, serialization.NoEncryption()))
        return hashlib.sha256(certificate.public_bytes(serialization.Encoding.DER)).hexdigest()

    certificate = issue_certificate(folder / "test.pem", now + dt.timedelta(days=1))
    expired = issue_certificate(folder / "expired.pem", now - dt.timedelta(days=1))

    auth = DummyAuthorizer()
    auth.add_user(user, secret, str(root), perm="elradfmw")
    auth.add_user("readonly", secret, str(root), perm="elr")

    class Plain(FTPHandler):
        authorizer = auth

    class Secure(TLS_FTPHandler):
        authorizer = auth
        certfile = str(folder / "test.pem")
        tls_control_required = True
        tls_data_required = True

    class DeniedData(Secure):
        def ftp_PROT(self, line):
            self.respond("534 Encrypted data connection rejected")

    class Expired(Secure):
        ssl_context = None
        keyfile = certfile = str(folder / "expired.pem")

    loop = IOLoop()
    ftp_servers = [FTPServer((ADDRESS, 0), handler, ioloop=loop) for handler in (Plain, Secure, DeniedData, Expired)]
    thread = threading.Thread(target=loop.loop, kwargs={"timeout": 0.1}, daemon=True)
    thread.start()
    ftp_port, ftps_port, denied_port, expired_port = [server.socket.getsockname()[1] for server in ftp_servers]
    manifest = dict(username=user, password=secret, fingerprint=host_key.get_fingerprint(),
                    keyPath=str(key_path), httpPort=http_port, sshPort=ssh.get_port(),
                    sftpOnlyUser=SftpOnlyServer.username, sftpOnlyPort=sftp_only.get_port(),
                    ftpPort=ftp_port, ftpsPort=ftps_port, deniedPort=denied_port,
                    certificate=certificate, expiredPort=expired_port, expiredCertificate=expired)
    info.write_text(json.dumps(manifest), encoding="utf-8")
    stop = info.with_suffix(".stop")
    try:
        while not stop.exists():
            await asyncio.sleep(0.25)
        stop.unlink()
    finally:
        info.unlink()
        ssh.close()
        sftp_only.close()
        web.close()
        await ssh.wait_closed()
        await sftp_only.wait_closed()
        await web.wait_closed()
        loop.close()
        thread.join(2)


if __name__ == "__main__":
    manifest_path = Path(sys.argv[1]).resolve()
    if manifest_path.exists() or manifest_path.with_suffix(".stop").exists():
        sys.exit("Use a fresh manifest path")
    with tempfile.TemporaryDirectory(prefix="portbridge-", dir=manifest_path.parent) as temp:
        asyncio.run(serve(manifest_path, Path(temp)))
