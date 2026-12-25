"""Exercise the PRC adapter against an installed template, without attaching to SW."""
import argparse
from hashlib import sha256
from pathlib import Path
import tempfile
from mcp_client import Client


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--dll', type=Path, required=True)
    parser.add_argument('--source', type=Path, required=True)
    args = parser.parse_args()
    original = args.source.read_bytes()
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp)
        source = root / 'original.PRC'
        output = root / 'new.PRC'
        source.write_bytes(original)
        client = Client(args.dll, root / 'server.log')
        try:
            def inspect(path):
                return client.tool('sw_plastics', action='prc_read', nativeParameters={'source': str(path)})

            initial = inspect(source)
            assert initial['sha256'].lower() == sha256(original).hexdigest()
            section = 1 if len(initial['sections']) > 1 else 0
            edit = {k: {'expected': v, 'value': v + 0.125}
                    for k, v in initial['sections'][section].items()}
            request = dict(source=str(source), output=str(output), sha256=initial['sha256'],
                           section=section, changes=edit)

            def sync(fail=False, **updates):
                return client.tool('sw_plastics', action='prc_sync', expect_error=fail,
                                   nativeParameters={**request, **updates})

            for invalid in [dict(sha256='bad'), dict(section=-1), dict(section=999),
                            dict(changes={}), dict(changes={'31002': {'expected': -1, 'value': 3}}),
                            dict(changes={'31007': {'expected': 0, 'value': 1}}),
                            dict(changes={'31002': {**edit['31002'], 'value': 1.0000001}}),
                            dict(output=str(output.with_suffix('.txt')))]:
                sync(True, **invalid)
                assert not output.exists()
            sync(True, output=str(source))
            result = sync()
            expected = initial['sections']
            expected[section] = {k: v['value'] for k, v in edit.items()}
            assert result['studyApplied'] is False and result['sections'] == expected
            assert inspect(output)['sections'] == expected
            assert result['sha256'].lower() == sha256(output.read_bytes()).hexdigest()
            sync(True)
            assert source.read_bytes() == original and args.source.read_bytes() == original
            assert inspect(output)['sections'] == expected
            source.write_bytes(original.replace(b'Strc= 31001', b'Strc= 31002', 1))
            client.tool('sw_plastics', action='prc_read', nativeParameters={'source': str(source)}, expect_error=True)
            print(f'PASS {len(client.calls)} calls, {len(expected)} sections, {len(edit)} edits, '
                  f'original sha256={initial["sha256"]}')
        finally:
            client.stop()


if __name__ == '__main__':
    main()
