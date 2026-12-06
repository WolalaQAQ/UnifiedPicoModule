"""Actual Rust PC Studio result_packet -> production C# receiver and module Write; synthetic packets only."""
import argparse
import base64
import json
from pathlib import Path
import queue
import socket
import struct
import subprocess
import threading
import time


def resolve_cargo_manifest(path: Path) -> Path:
    resolved = path.resolve()
    if resolved.is_file() and resolved.name.lower() == 'cargo.toml':
        return resolved
    for candidate in (
        resolved / 'Cargo.toml',
        resolved / 'src-tauri' / 'Cargo.toml',
        resolved.parent / 'Cargo.toml',
        resolved.parent.parent / 'Cargo.toml',
    ):
        if candidate.is_file():
            return candidate
    raise FileNotFoundError(f'Could not locate pc-studio/src-tauri/Cargo.toml from {path}')


class RustWireEncoder:
    def __init__(self, manifest: Path, cargo: str = 'cargo'):
        self.wire_rs = manifest.parent / 'src' / 'wire.rs'
        if not self.wire_rs.is_file():
            raise FileNotFoundError(f'Missing Rust wire encoder source: {self.wire_rs}')
        self.wire_bytes_before = self.wire_rs.read_bytes()
        build = subprocess.run(
            [cargo, 'build', '--quiet', '--manifest-path', str(manifest), '--example', 'wire_encode'],
            capture_output=True, text=True, encoding='utf-8',
        )
        if build.returncode != 0:
            raise RuntimeError(f'Failed to build Rust wire_encode example:\n{build.stdout}\n{build.stderr}')
        self.proc = subprocess.Popen(
            [cargo, 'run', '--quiet', '--manifest-path', str(manifest), '--example', 'wire_encode'],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, encoding='utf-8',
        )

    def encode(self, session: int, seq: int, state: int = 1, age: float = 0.0, extended: bool = False) -> bytes:
        assert self.proc.stdin and self.proc.stdout
        source_session = session + 10_000
        req = {
            'kind': 'tjr',
            'source_session': source_session,
            'output_session': session,
            'seq': seq,
            'state': state,
            'left': 0.6,
            'right': 0.1,
            'out': 0.8,
            'age': float(age),
            'extended': extended,
            'up': 0.7 if extended else 0.0,
            'down': 0.2 if extended else 0.0,
            'roll': 0.4 if extended else 0.0,
        }
        self.proc.stdin.write(json.dumps(req) + '\n')
        self.proc.stdin.flush()
        line = self.proc.stdout.readline()
        if not line:
            err = self.proc.stderr.read() if self.proc.stderr else ''
            raise RuntimeError(f'Rust wire_encode exited unexpectedly: {err}')
        resp = json.loads(line)
        if 'error' in resp:
            raise RuntimeError(f"Rust wire_encode error: {resp['error']}")
        pkt = base64.b64decode(resp['packet'])
        assert struct.unpack_from('<Q', pkt, 8)[0] == session, (
            f'TJR offset 8 must carry output_session={session}, not source_session={source_session}'
        )
        return pkt

    def close(self) -> bool:
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
            self.proc.wait(timeout=5)
        finally:
            if self.proc.poll() is None:
                self.proc.terminate()
                self.proc.wait(timeout=3)
        return self.wire_rs.read_bytes() == self.wire_bytes_before


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--dll', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--pc-studio', '--pc-wire', dest='pc_studio', type=Path, required=True,
                        help='Path to PicoET-Enhance pc-studio/src-tauri/Cargo.toml (or pc-studio directory)')
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--cargo', default='cargo')
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)

    manifest = resolve_cargo_manifest(args.pc_studio)
    encoder = RustWireEncoder(manifest, cargo=args.cargo)
    try:
        encode = encoder.encode
        cases = {}
        for no_face in (False, True):
            name = 'foreign-face' if no_face else 'pico-face'
            process = subprocess.Popen([args.dotnet, str(args.dll.resolve()), '--probe', *(['--no-face'] if no_face else [])],
                                       stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
            lines, messages = [], queue.Queue()
            def read():
                for line in process.stdout:
                    lines.append(line)
                    messages.put(json.loads(line))
            reader = threading.Thread(target=read, daemon=True)
            reader.start()
            try:
                ready = messages.get(timeout=5)
                assert ready['ready']
                endpoint = ('127.0.0.1', ready['port'])
                rows = []
                with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sender:
                    def send(data):
                        sender.sendto(data, endpoint)
                        row = messages.get(timeout=2)
                        rows.append(row)
                        if no_face:
                            assert all(abs(row[k]-.731) < .00001 for k in ('out', 'left', 'right', 'up', 'down', 'roll')), row
                        return row
                    first = send(encode(100, 10))
                    if not no_face:
                        assert abs(first['out']-.8) < .00001
                    negative = send(encode(100, 11, 2))
                    if not no_face:
                        assert negative['out'] == negative['left'] == negative['right'] == 0
                    assert not send(encode(100, 10))['accepted']
                    positive = encode(200, 1)
                    assert send(positive)['accepted']
                    due = time.monotonic()+.6
                    while time.monotonic() < due:
                        duplicate = send(positive)
                        assert not duplicate['accepted']
                        time.sleep(.01)
                    if not no_face:
                        assert abs(duplicate['out']-.17) < .00001
                    assert not send(encode(100, 12))['accepted']
                    assert send(encode(300, 1))['accepted']
                    invalid = send(encode(300, 1, 8))
                    if not no_face:
                        assert abs(invalid['out']-.17) < .00001
                    assert send(encode(300, 2, age=400))['reason'] == 'stale-source'
                    assert send(encode(300, 3)[:25])['reason'] == 'reject-length'
                    extended = send(encode(400, 1, extended=True))
                    if not no_face:
                        for key, value in [('up', .7), ('down', .2), ('roll', .4)]:
                            assert abs(extended[key]-value) < .00001, extended
                    absent = send(encode(400, 2, 2, extended=True))
                    if not no_face:
                        assert all(absent[k] == 0 for k in ('out', 'left', 'right', 'up', 'down', 'roll')), absent
                    assert not send(encode(400, 1, extended=True))['accepted']
                    send(encode(400, 3, extended=True))
                    legacy = send(encode(500, 1))
                    if not no_face:
                        assert legacy['up'] == legacy['down'] == legacy['roll'] == 0, legacy
                    assert send(encode(500, 1, 16))['accepted']
                assert messages.get(timeout=3)['socket_released']
                process.wait(timeout=3)
                reader.join(1)
                stderr = process.stderr.read()
                assert process.returncode == 0, stderr
                with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as rebound:
                    rebound.bind(endpoint)
                cases[name] = {'passed': True, 'packets': len(rows), 'socket_rebound': True}
                (args.output/(name+'.json')).write_text(json.dumps(rows, indent=2), encoding='utf-8')
                (args.output/(name+'.stdout.log')).write_text(''.join(lines), encoding='utf-8')
                (args.output/(name+'.stderr.log')).write_text(stderr, encoding='utf-8')
            finally:
                if process.poll() is None:
                    process.terminate()
                    process.wait(3)
        pc_wire_unchanged = encoder.close()
    except Exception:
        encoder.close()
        raise

    result = {'passed': all(v['passed'] for v in cases.values()), 'cases': cases,
              'pc_wire_unchanged': pc_wire_unchanged,
              'coverage': 'Synthetic TJR1/TJR2 packets from the actual Rust PC-studio encoder (wire.rs) to production C# and real SDK Write; no model, headset or host UI'}
    (args.output/'result.json').write_text(json.dumps(result, indent=2), encoding='utf-8')
    print(json.dumps(result, indent=2))
    assert result['pc_wire_unchanged']


if __name__ == '__main__':
    main()
