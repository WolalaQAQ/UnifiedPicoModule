"""Actual Rust PC Studio MFR1 encoder -> production C# receiver/Write, deterministic batch and UDP."""
import argparse
import base64
import json
from pathlib import Path
import queue
import socket
import struct
import subprocess
import sys
import threading
import time


# Independent expected SDK correspondence, not imported from the C# mapper.
TARGETS = [
    ('CheekPuffLeft', 'CheekPuffRight'), ('CheekSquintLeft',), ('CheekSquintRight',),
    ('JawForward',), ('JawLeft',), ('JawOpen',), ('JawRight',), ('MouthClosed',),
    ('MouthDimpleLeft',), ('MouthDimpleRight',), ('MouthFrownLeft',), ('MouthFrownRight',),
    ('LipFunnelUpperLeft', 'LipFunnelUpperRight', 'LipFunnelLowerLeft', 'LipFunnelLowerRight'),
    ('MouthUpperLeft', 'MouthLowerLeft'), ('MouthLowerDownLeft',), ('MouthLowerDownRight',),
    ('MouthPressLeft',), ('MouthPressRight',),
    ('LipPuckerUpperLeft', 'LipPuckerUpperRight', 'LipPuckerLowerLeft', 'LipPuckerLowerRight'),
    ('MouthUpperRight', 'MouthLowerRight'), ('LipSuckLowerLeft', 'LipSuckLowerRight'),
    ('LipSuckUpperLeft', 'LipSuckUpperRight'), ('MouthRaiserLower',), ('MouthRaiserUpper',),
    ('MouthCornerPullLeft', 'MouthCornerSlantLeft'), ('MouthCornerPullRight', 'MouthCornerSlantRight'),
    ('MouthStretchLeft',), ('MouthStretchRight',), ('MouthUpperUpLeft', 'MouthUpperDeepenLeft'),
    ('MouthUpperUpRight', 'MouthUpperDeepenRight'), ('NoseSneerLeft',), ('NoseSneerRight',),
    ('TongueOut',), ('TongueLeft',), ('TongueRight',), ('TongueUp',), ('TongueDown',),
    ('CheekPuffLeft',), ('CheekPuffRight',), ('CheekSuckLeft',), ('CheekSuckRight',),
    ('MouthTightenerLeft',), ('MouthTightenerRight',), ('TongueRoll',),
    ('MouthUpperLeft',), ('MouthUpperRight',), ('MouthLowerLeft',), ('MouthLowerRight',),
    ('LipFunnelUpperLeft', 'LipFunnelUpperRight'), ('LipFunnelLowerLeft', 'LipFunnelLowerRight'),
]
NATIVE = set(name for targets in TARGETS[:33] for name in targets)
EXTENSIONS = set(name for targets in TARGETS[33:] for name in targets) - NATIVE
ALL_TARGETS = NATIVE | EXTENSIONS
UNOWNED = {'JawBackward', 'TongueCurlUp', 'TongueBendDown', 'TongueTwistLeft', 'TongueFlat', 'EyeWideLeft'}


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
        self.manifest = manifest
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

    def _call(self, payload: dict) -> dict:
        assert self.proc.stdin and self.proc.stdout
        self.proc.stdin.write(json.dumps(payload, allow_nan=False) + '\n')
        self.proc.stdin.flush()
        line = self.proc.stdout.readline()
        if not line:
            err = self.proc.stderr.read() if self.proc.stderr else ''
            raise RuntimeError(f'Rust wire_encode exited unexpectedly: {err}')
        resp = json.loads(line)
        if 'error' in resp:
            raise RuntimeError(f"Rust wire_encode error: {resp['error']}")
        return resp

    def schema(self) -> dict:
        return self._call({'kind': 'schema'})

    def face_result_packet(self, seq: int, values, mask: int, session: int = 100, age: float = 0.0, state: int = 0) -> bytes:
        clean = [None if (v != v) else float(v) for v in values]
        source_session = session + 10_000
        resp = self._call({
            'kind': 'mfr1',
            'seq': seq,
            'source_session': source_session,
            'output_session': session,
            'mask': mask,
            'age': float(age),
            'state': state,
            'values': clean,
        })
        pkt = base64.b64decode(resp['packet'])
        assert struct.unpack_from('<Q', pkt, 8)[0] == session, (
            f'MFR1 offset 8 must carry output_session={session}, not source_session={source_session}'
        )
        return pkt

    def result_packet(self, seq: int, session: int, state: int, left: float, right: float, out: float,
                      age: float = 0.0, extended: bool = False, up: float = 0.0, down: float = 0.0, roll: float = 0.0) -> bytes:
        source_session = session + 10_000
        resp = self._call({
            'kind': 'tjr',
            'seq': seq,
            'source_session': source_session,
            'output_session': session,
            'state': state,
            'left': float(left),
            'right': float(right),
            'out': float(out),
            'age': float(age),
            'extended': extended,
            'up': float(up),
            'down': float(down),
            'roll': float(roll),
        })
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
    parser.add_argument('--pc-studio', '--pc-wire', dest='pc_studio', type=Path, required=True,
                        help='Path to PicoET-Enhance pc-studio/src-tauri/Cargo.toml (or pc-studio directory)')
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--cargo', default='cargo')
    parser.add_argument('--batch-only', action='store_true')
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)

    manifest = resolve_cargo_manifest(args.pc_studio)
    encoder = RustWireEncoder(manifest, cargo=args.cargo)
    try:
        meta = encoder.schema()
        ALL_VALID = int(meta['all_valid'])
        CHANNELS = list(meta['channels'])
        SCHEMA = str(meta['schema'])
        assert len(CHANNELS) == len(TARGETS) == 50

        def encode(seq, values, mask, session=100, age=0., state=0):
            return encoder.face_result_packet(seq, values, mask, session=session, age=age, state=state)

        values = [(index+1)/50 for index in range(50)]
        rows = []
        expected = {name: .731 for name in ALL_TARGETS | UNOWNED}
        owned = set()

        def baseline():
            for name in NATIVE:
                expected[name] = .23 if name == 'JawOpen' else .17 if name == 'TongueOut' else 0.
            for name in EXTENSIONS:
                expected[name] = 0.

        def fresh(packet, mask, controls, **extra):
            nonlocal owned
            # Unset native targets retain the Bridge/pipeline baseline written just before Apply;
            # previously-owned non-native extensions not present in this mask clear to 0.
            for name in NATIVE:
                expected[name] = .23 if name == 'JawOpen' else .17 if name == 'TongueOut' else 0.
            for name in owned:
                expected[name] = 0.
            current = set()
            for index, targets in enumerate(TARGETS):
                if mask & (1 << index):
                    for name in targets:
                        expected[name] = controls[index]
                        if name in EXTENSIONS:
                            current.add(name)
            owned = current
            rows.append(dict(packet=base64.b64encode(packet).decode(), accepted=True,
                             expected=expected.copy(), advanceMs=11, **extra))

        for index in range(50):
            controls = [float('nan')] * 50
            controls[index] = values[index]
            fresh(encode(index+1, controls, 1 << index), 1 << index, controls)
        full = encode(51, values, ALL_VALID)
        fresh(full, ALL_VALID, values)
        rows.append(dict(packet=base64.b64encode(full).decode(), accepted=False,
                         reason='duplicate-seq', expected=expected.copy()))
        bad = bytearray(encode(52, values, ALL_VALID)); bad[255] = 255  # Non-finite final supported float.
        rows.append(dict(packet=base64.b64encode(bad).decode(), accepted=False,
                         reason='reject-numeric', expected=expected.copy()))
        # Upper-only must not erase an unsupported Lower; zero Out must not gate directions.
        controls = [0.] * 50
        for name, value in [('MouthUpperLeft', .81), ('TongueLeft', .10), ('TongueUp', .20), ('TongueRoll', .33)]:
            controls[CHANNELS.index(name)] = value
        mask = sum(1 << CHANNELS.index(name) for name in ('MouthUpperLeft', 'TongueOut', 'TongueLeft', 'TongueUp', 'TongueRoll'))
        fresh(encode(52, controls, mask), mask, controls)
        # 6-tongue-only partial mask (0x81F00000000) preserves native JawOpen=.23; explicit off (JawOpen bit=1, val=0) zeros it.
        six_tongue = sum(1 << CHANNELS.index(name) for name in ('TongueOut', 'TongueLeft', 'TongueRight', 'TongueUp', 'TongueDown', 'TongueRoll'))
        assert six_tongue == 0x81F00000000
        t_controls = [0.] * 50
        for name, value in [('TongueOut', .75), ('TongueLeft', .25), ('TongueRight', .15), ('TongueUp', .40), ('TongueDown', .20), ('TongueRoll', .55)]:
            t_controls[CHANNELS.index(name)] = value
        fresh(encode(53, t_controls, six_tongue), six_tongue, t_controls)
        assert expected['JawOpen'] == .23
        fresh(encode(54, t_controls, six_tongue | (1 << CHANNELS.index('JawOpen'))), six_tongue | (1 << CHANNELS.index('JawOpen')), t_controls)
        assert expected['JawOpen'] == 0.
        baseline(); owned.clear()
        rows.append(dict(advanceMs=351, expected=expected.copy()))
        rows.append(dict(packet=base64.b64encode(full).decode(), accepted=False,
                         reason='old-seq', expected=expected.copy()))
        fresh(encode(1, values, ALL_VALID, session=200), ALL_VALID, values)
        rows.append(dict(packet=base64.b64encode(encode(99, values, ALL_VALID)).decode(),
                         accepted=False, reason='retired-session', expected=expected.copy()))
        legacy = encoder.result_packet(999, 999, 1, .6, .1, .8)
        rows.append(dict(packet=base64.b64encode(legacy).decode(), accepted=False,
                         reason='legacy-after-mouth', expected=expected.copy()))
        baseline(); owned.clear()
        release = encode(1, [float('nan')]*50, 0, session=200)
        rows.append(dict(packet=base64.b64encode(release).decode(), accepted=True,
                         reason='mouth-release', expected=expected.copy()))

        batch = args.output/'batch.jsonl'
        batch.write_text(''.join(json.dumps(row)+'\n' for row in rows), encoding='utf-8')
        result = subprocess.run([args.dotnet, str(args.dll.resolve()), '--mfr-batch', str(batch.resolve()),
                                 str((args.output/'batch-result.json').resolve())], capture_output=True, timeout=30)
        (args.output/'batch.stdout.log').write_bytes(result.stdout)
        (args.output/'batch.stderr.log').write_bytes(result.stderr)
        assert result.returncode == 0, (result.stdout+result.stderr).decode('utf-8', errors='replace')
        report = json.loads((args.output/'batch-result.json').read_text())
        assert report['schema'] == SCHEMA and report['channels'] == list(CHANNELS)

        foreign = args.output/'foreign.jsonl'
        foreign.write_text(json.dumps(dict(packet=base64.b64encode(encode(1, values, ALL_VALID)).decode(),
            ownsFace=False, accepted=True, expected={name: .731 for name in ALL_TARGETS | UNOWNED}))+'\n', encoding='utf-8')
        result = subprocess.run([args.dotnet, str(args.dll.resolve()), '--mfr-batch', str(foreign.resolve()),
                                 str((args.output/'foreign-result.json').resolve())], capture_output=True, timeout=30)
        assert result.returncode == 0, (result.stdout+result.stderr).decode('utf-8', errors='replace')

        udp_cases = {}
        if not args.batch_only:
            for no_face in (False, True):
                name = 'foreign-face' if no_face else 'pico-face'
                command = [args.dotnet, str(args.dll.resolve()), '--probe', '--finish-on-release']
                if no_face:
                    command.append('--no-face')
                process = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
                messages, lines = queue.Queue(), []

                def read():
                    for line in process.stdout:
                        lines.append(line)
                        messages.put(json.loads(line))

                reader = threading.Thread(target=read, daemon=True); reader.start()
                try:
                    ready = messages.get(timeout=5)
                    assert ready['ready'] and ready['channels'] == list(CHANNELS)
                    endpoint = ('127.0.0.1', ready['port'])
                    responses = []
                    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sender:
                        def send(packet):
                            sender.sendto(packet, endpoint)
                            row = messages.get(timeout=2); responses.append(row)
                            if no_face:
                                assert all(abs(weight-.731) < .00001 for weight in row['shapes'].values())
                            return row

                        first = encode(1, values, ALL_VALID)
                        row = send(first); assert row['accepted']
                        if not no_face:
                            assert abs(row['shapes']['MouthUpperLeft']-.90) < .00001
                            assert abs(row['shapes']['LipFunnelLowerRight']-1.) < .00001
                        assert not send(first)['accepted']
                        assert send(legacy)['reason'] == 'legacy-after-mouth'
                        assert send(first[:25])['reason'] == 'reject-length'
                        time.sleep(.36)
                        row = send(first); assert not row['accepted']
                        if not no_face:
                            assert abs(row['out']-.17) < .00001 and row['shapes']['CheekSuckLeft'] == 0.
                        row = send(encode(1, values, ALL_VALID, session=300)); assert row['accepted']
                        assert send(encode(99, values, ALL_VALID))['reason'] == 'retired-session'
                        row = send(encode(1, values, ALL_VALID, session=300, state=1)); assert row['accepted']
                        if not no_face:
                            assert row['shapes']['CheekSuckLeft'] == 0. and row['shapes']['TongueCurlUp'] == .731
                    assert messages.get(timeout=3)['socket_released']
                    process.wait(timeout=3); reader.join(1)
                    stderr = process.stderr.read(); assert process.returncode == 0, stderr
                    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as rebound:
                        rebound.bind(endpoint)
                    (args.output/(name+'.json')).write_text(json.dumps(responses, indent=2), encoding='utf-8')
                    (args.output/(name+'.stdout.log')).write_text(''.join(lines), encoding='utf-8')
                    (args.output/(name+'.stderr.log')).write_text(stderr, encoding='utf-8')
                    udp_cases[name] = dict(passed=True, packets=len(responses), socket_rebound=True)
                finally:
                    if process.poll() is None:
                        process.terminate(); process.wait(3)
        encoder_unchanged = encoder.close()
    except Exception:
        encoder.close()
        raise

    summary = dict(passed=True, schema=SCHEMA, batch_steps=len(rows), foreign_batch=True, udp=udp_cases,
                   encoder_unchanged=encoder_unchanged,
                   coverage='Actual Rust face_result_packet (wire.rs), all 50 masks and SDK targets, production C# Write, synthetic loopback; no model or host UI')
    assert summary['encoder_unchanged']
    (args.output/'result.json').write_text(json.dumps(summary, indent=2), encoding='utf-8')
    print(json.dumps(summary, indent=2))


if __name__ == '__main__':
    main()
