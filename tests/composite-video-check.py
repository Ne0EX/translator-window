"""Exercise the real compositor with mocked ffprobe/ffmpeg; no video decoding or rendering."""
import contextlib
import datetime as dt
import io
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
from unittest.mock import patch


script = Path(__file__).with_name('composite-video.py')
start = dt.datetime(2030, 1, 1, tzinfo=dt.timezone.utc)
for shown, scrolls in (([2, 10], [6, 12]), ([2], [12]), ([2], [])):
    with tempfile.TemporaryDirectory(prefix='composite-tail-') as folder:
        root = Path(folder)
        run = root / 'run'
        run.mkdir()
        (root / 'ffmpeg.log').write_text(f'start: {start.timestamp():.3f}', encoding='utf-8')
        (run / 'driver.log').write_text('\n'.join(
            f'flow: scroll {index} utc {(start + dt.timedelta(seconds=at)).isoformat()}'
            for index, at in enumerate(scrolls)), encoding='utf-8-sig')
        for at in shown:
            stamp = (start + dt.timedelta(seconds=at)).strftime('%Y%m%d-%H%M%S') + '000'
            (run / f'{stamp}-test.layer.png').touch()

        def probe(command):
            assert command[0] == 'ffprobe', command
            return b'20.0\n' if 'format=duration' in command else b'3840,2160\n'

        with patch.object(sys, 'argv', [str(script), folder, '1,2,1279,721']), \
                patch.object(subprocess, 'check_output', side_effect=probe), \
                patch.object(subprocess, 'run') as render, contextlib.redirect_stdout(io.StringIO()):
            runpy.run_path(str(script), run_name='__main__')
        render.assert_called_once()
        command = render.call_args.args[0]
        assert command[0] == 'ffmpeg' and render.call_args.kwargs == {'check': True}
        chain = command[command.index('-filter_complex') + 1]
        assert f"between(t,{shown[-1]:.3f},20.000)" in chain, chain
        if len(shown) > 1:
            assert 'between(t,2.000,6.000)' in chain, chain
        assert 'crop=1278:720:1:2' in chain, chain
print('PASS: the final layer reaches video end, including older final-scroll logs; earlier navigation intervals remain intact.')
