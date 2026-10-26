"""composite-video.py <record dir>: lays each exported live caption layer over the screen recording from its export
until the driver's next scroll, holds the final layer to the end, crops to the captured window and writes video.mp4.
The overlay is excluded from screen capture by design, so the recording alone shows the page without captions."""
import datetime as dt, glob, json, os, re, subprocess, sys

root = sys.argv[1]
run = os.path.join(root, 'run')
log = open(os.path.join(root, 'ffmpeg.log'), encoding='utf-8', errors='replace').read()
start = float(re.search(r'start: (\d+\.\d+)', log).group(1))  # gdigrab stamps frames with wall-clock time
utc = lambda text: dt.datetime.fromisoformat(text.replace('Z', '+00:00')).timestamp()

scrolls = []
for line in open(os.path.join(run, 'driver.log'), encoding='utf-8-sig'):
    hit = re.search(r'flow: scroll \d+ utc (\S+)', line)
    if hit:
        scrolls.append(utc(re.sub(r'(\.\d{6})\d+', r'\1', hit.group(1))))  # PowerShell writes 7 fraction digits
end_of_video = float(subprocess.check_output(['ffprobe', '-v', 'error', '-show_entries', 'format=duration', '-of',
                                              'csv=p=0', os.path.join(root, 'screen.mkv')]).decode().strip())

layers = []
# Export names start with the UTC time the shown captions were accepted (yyyyMMdd-HHmmssfff).
for path in sorted(glob.glob(os.path.join(run, '*.layer.png'))):
    shown = dt.datetime.strptime(os.path.basename(path)[:18], '%Y%m%d-%H%M%S%f').replace(tzinfo=dt.timezone.utc).timestamp()
    hidden = next((s for s in scrolls if s > shown), start + end_of_video)
    layers.append((path, shown - start, hidden - start))
assert layers, 'no exported caption layers'
layers[-1] = (layers[-1][0], layers[-1][1], end_of_video)
crop = (0, 0, *map(int, subprocess.check_output(['ffprobe', '-v', 'error', '-select_streams', 'v', '-show_entries',
        'stream=width,height', '-of', 'csv=p=0', os.path.join(root, 'screen.mkv')]).decode().strip().split(',')))

inputs, chain, last = ['-i', os.path.join(root, 'screen.mkv')], [], '0:v'
for index, (layer, a, b) in enumerate(layers, 1):
    inputs += ['-i', layer]
    chain.append(f"[{last}][{index}:v]overlay=0:0:enable='between(t,{a:.3f},{b:.3f})'[v{index}]")
    last = f'v{index}'
x, y, w, h = map(int, sys.argv[2].split(',')) if len(sys.argv) > 2 else crop  # optional x,y,w,h, e.g. the page column
chain.append(f'[{last}]crop={w // 2 * 2}:{h // 2 * 2}:{x}:{y},scale=1080:-2[out]')
subprocess.run(['ffmpeg', '-y', *inputs, '-filter_complex', ';'.join(chain), '-map', '[out]', '-c:v', 'libx264',
                '-preset', 'medium', '-crf', '24', '-pix_fmt', 'yuv420p', '-movflags', '+faststart',
                os.path.join(root, 'video.mp4')], check=True)
for layer, a, b in layers:
    print(f'{os.path.basename(layer)} shown {a:7.2f}s to {b:7.2f}s')
