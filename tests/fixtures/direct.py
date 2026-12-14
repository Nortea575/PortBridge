"""Isolated direct copy test. Requires asyncssh, sh, stat -c and OpenSSH (on Windows use Git for Windows).
Run python -B direct.py <scratch>/fixture.json, then create fixture.stop to close both loopback hosts.
"""

import asyncio
import hashlib
import json
import os
import re
import secrets
import stat
import sys
import tempfile
from pathlib import Path

import asyncssh

HOST = "127.0.0.1"
NAME = "报告 '$x' (1).bin"
SOURCE = "/data/" + NAME


class MetadataOnly(asyncssh.SFTPServer):
    def read(self, file_obj, offset, size):
        raise asyncssh.SFTPPermissionDenied("The desktop must never read source data")


class Receiver(asyncssh.SFTPServer):
    async def scandir(self, path):
        if path == b"/":
            yield asyncssh.SFTPName(b"linked", attrs=asyncssh.SFTPAttrs(
                type=asyncssh.FILEXFER_TYPE_SYMLINK, permissions=stat.S_IFLNK | 0o777))
        async for entry in super().scandir(path):
            if path == b"/slow" and entry.filename.endswith(b".part"):
                # Windows can cache the directory entry's size until the writer closes its handle.
                entry.attrs = await self.convert_attrs(self.lstat(path + b"/" + entry.filename))
            yield entry

    async def write(self, file_obj, offset, data):
        folder = Path(os.fsdecode(file_obj.name)).parent
        if folder.name == "slow":
            await asyncio.sleep(0.15)
        if folder.name == "racing" and offset == 0:
            (folder / NAME).write_bytes(b"keep-me")
        if folder.name == "truncated":
            return len(data)
        return super().write(file_obj, offset, data)


async def serve(info, folder):
    secret = secrets.token_hex(20)
    sender_key, receiver_key, identity = [asyncssh.generate_private_key("ssh-ed25519") for _ in range(3)]
    identity.write_private_key(folder / "ephemeral.key")
    (folder / "ephemeral.key").chmod(0o600)
    source, target = folder / "source", folder / "target"
    (source / "data").mkdir(parents=True)
    destinations = ("接收 目录", "racing", "slow", "truncated", "untrusted")
    for name in destinations:
        (target / name).mkdir(parents=True)
    sample = source / "data" / NAME
    sample.write_bytes(secrets.token_bytes(4 * 1024 * 1024))
    sha = hashlib.sha256(sample.read_bytes()).hexdigest()

    class Server(asyncssh.SSHServer):
        def password_auth_supported(self):
            return True

        def validate_password(self, username, password):
            return username == "bridge" and password == secret

        def public_key_auth_supported(self):
            return True

        def validate_public_key(self, username, key):
            return username == "bridge" and key == identity.convert_to_public()

    async def start_target():
        return await asyncssh.create_server(Server, HOST, 0, server_host_keys=[receiver_key],
                                            sftp_factory=lambda c: Receiver(c, chroot=target))

    known, unknown = await start_target(), await start_target()
    (folder / "hosts").write_bytes(f"[{HOST}]:{known.get_port()} ".encode() + receiver_key.export_public_key())
    (folder / "isolated.conf").write_text(
        "Host *\n  UserKnownHostsFile hosts\n  GlobalKnownHostsFile /dev/null\n  IdentityFile ephemeral.key\n"
        "  IdentityAgent none\n  IdentitiesOnly yes\n  PreferredAuthentications publickey\n", encoding="ascii")

    if os.name == "nt":
        tools = Path(os.environ["ProgramFiles"]) / "Git" / "usr" / "bin"
        shell = tools / "sh.exe"
        env = dict(PATH=str(tools), HOME=str(folder), SYSTEMROOT=os.environ["SYSTEMROOT"], TMP=str(folder))
        source_path = "/" + sample.drive[0].lower() + sample.as_posix()[2:]
    else:
        shell = "/bin/sh"
        env = dict(PATH="/usr/bin:/bin", HOME=str(folder), LANG="C.UTF-8")
        source_path = sample.as_posix()

    # Only the fixed local test command below can execute. The supplied request must match it exactly.
    def expected(port):
        return ('IFS= read -r src && [ -f "$src" ] && [ ! -L "$src" ] && '
                f'''[ "$(stat -c %s:%Y -- "$src")" = '{sample.stat().st_size}:{int(sample.stat().st_mtime)}' ] || exit 42\n'''
                'exec sftp -q -b - -oBatchMode=yes -oStrictHostKeyChecking=yes -oUpdateHostKeys=no -oForwardAgent=no '
                '-oClearAllForwardings=yes -oPermitLocalCommand=no -oControlPath=none -oConnectTimeout=15 '
                f"-oServerAliveInterval=15 -oServerAliveCountMax=3 -P {port} 'bridge@{HOST}'")

    async def direct(process):
        request = await process.stdin.read(8192)
        match = re.fullmatch(re.escape(SOURCE) + '\ncd "(/([^/]+)/[.]portbridge-[a-f0-9]{32})"\nput "' +
                             re.escape(SOURCE) + r'" "\1[.]part"' + '\n', request)
        if not match or match[2] not in destinations:
            process.exit(13)
            return
        command = expected(unknown.get_port() if match[2] == "untrusted" else known.get_port())
        if process.command != command:
            process.exit(14)
            return
        command = command.replace("exec sftp ", "exec sftp -F isolated.conf ")
        payload = f'{source_path}\ncd "{match[1]}"\nput "{source_path}" "{match[1]}.part"\n'
        child = await asyncio.create_subprocess_exec(shell, "-c", command, cwd=folder, env=env,
                                                     stdin=asyncio.subprocess.PIPE,
                                                     stdout=asyncio.subprocess.PIPE,
                                                     stderr=asyncio.subprocess.PIPE)
        process.signal_received = lambda signal: child.terminate() if child.returncode is None else None
        _, stderr = await child.communicate(payload.encode())
        if child.returncode and match[2] not in ("slow", "untrusted"):
            print("Source command exit", child.returncode, stderr.decode(errors="replace"), file=sys.stderr)
        process.exit(child.returncode if child.returncode >= 0 else 1)

    sender = await asyncssh.create_server(Server, HOST, 0, server_host_keys=[sender_key], process_factory=direct,
                                         sftp_factory=lambda c: MetadataOnly(c, chroot=source), line_editor=False)
    info.write_text(json.dumps(dict(sourcePort=sender.get_port(), sourceKey=sender_key.get_fingerprint(),
                                    targetPort=known.get_port(), unknownPort=unknown.get_port(),
                                    targetKey=receiver_key.get_fingerprint(), secret=secret,
                                    name=NAME, sha=sha, target=str(target))), encoding="utf-8")
    stop = info.with_suffix(".stop")
    try:
        while not stop.exists():
            await asyncio.sleep(0.25)
        stop.unlink()
    finally:
        info.unlink()
        for server in (sender, known, unknown):
            server.close()
            await server.wait_closed()


if __name__ == "__main__":
    manifest_path = Path(sys.argv[1]).resolve()
    if manifest_path.exists() or manifest_path.with_suffix(".stop").exists():
        sys.exit("Use a fresh manifest path")
    with tempfile.TemporaryDirectory(prefix="portbridge-direct-", dir=manifest_path.parent) as temp:
        asyncio.run(serve(manifest_path, Path(temp)))
