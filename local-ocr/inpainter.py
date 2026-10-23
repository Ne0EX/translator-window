"""Art reconstruction under source lettering: LaMa (Suvorov et al., 2021) with the manga/anime weights of
dreMaz/AnimeMangaInpainting (MIT). The generator below follows LaMa's published big-lama layout: a 7x7 stem, three
strided convolutions, 18 fast-Fourier-convolution residual blocks with three quarters of the channels in the global
(spectral) branch, and three transposed convolutions back to RGB."""
from pathlib import Path

import numpy as np

MODEL_FILE = "lama_large_512px.ckpt"
MODEL_URL = "https://huggingface.co/dreMaz/AnimeMangaInpainting/resolve/main/lama_large_512px.ckpt"
MODEL_SHA256 = "11d30fbb3000fb2eceae318b75d9ced9229d99ae990a7f8b3ac35c8d31f2c935"
# The receptive field must see past the lettering: each crop carries this much page around the masked box.
CONTEXT = 0.6
# At 1024 LaMa's working memory pushed a 6 GB GPU past its limit beside the translator (pages 28-35 s); 512 costs ~0.5 PSNR.
MAX_SIDE = 512


def build_generator(torch):
    nn = torch.nn

    class FourierUnit(nn.Module):
        # A 1x1 convolution in the frequency domain: every output pixel sees the whole crop.
        def __init__(self, channels):
            super().__init__()
            self.conv_layer = nn.Conv2d(channels * 2, channels * 2, 1, bias=False)
            self.bn = nn.BatchNorm2d(channels * 2)
            self.relu = nn.ReLU(True)

        def forward(self, x):
            b, c, h, w = x.shape
            spectrum = torch.fft.rfftn(x.float(), dim=(-2, -1), norm="ortho")
            spectrum = torch.stack((spectrum.real, spectrum.imag), dim=2).reshape(b, c * 2, h, -1)
            spectrum = self.relu(self.bn(self.conv_layer(spectrum))).reshape(b, c, 2, h, -1)
            return torch.fft.irfftn(torch.complex(spectrum[:, :, 0], spectrum[:, :, 1]), s=(h, w), dim=(-2, -1), norm="ortho")

    class SpectralTransform(nn.Module):
        def __init__(self, channels_in, channels_out):
            super().__init__()
            self.conv1 = nn.Sequential(nn.Conv2d(channels_in, channels_out // 2, 1, bias=False),
                                       nn.BatchNorm2d(channels_out // 2), nn.ReLU(True))
            self.fu = FourierUnit(channels_out // 2)
            self.conv2 = nn.Conv2d(channels_out // 2, channels_out, 1, bias=False)

        def forward(self, x):
            x = self.conv1(x)
            return self.conv2(x + self.fu(x))

    class FFC(nn.Module):
        # Local and global channel groups exchange information through four paths; absent groups carry zero.
        def __init__(self, channels_in, channels_out, kernel, ratio_in, ratio_out, stride=1, padding=0):
            super().__init__()
            global_in, global_out = int(channels_in * ratio_in), int(channels_out * ratio_out)
            local_in, local_out = channels_in - global_in, channels_out - global_out
            self.ratio_out = ratio_out

            def conv(a, b):
                return nn.Conv2d(a, b, kernel, stride, padding, bias=False, padding_mode="reflect") if a and b else None
            self.convl2l, self.convl2g = conv(local_in, local_out), conv(local_in, global_out)
            self.convg2l = conv(global_in, local_out)
            self.convg2g = SpectralTransform(global_in, global_out) if global_in and global_out else None

        def forward(self, x):
            local, spectral = x if isinstance(x, tuple) else (x, None)

            def apply(module, value):
                return 0 if module is None or value is None else module(value)
            out_local = apply(self.convl2l, local) + apply(self.convg2l, spectral) if self.ratio_out != 1 else 0
            out_global = apply(self.convl2g, local) + apply(self.convg2g, spectral) if self.ratio_out != 0 else 0
            return out_local, out_global

    class FFC_BN_ACT(nn.Module):
        def __init__(self, channels_in, channels_out, kernel, ratio_in, ratio_out, stride=1, padding=0):
            super().__init__()
            self.ffc = FFC(channels_in, channels_out, kernel, ratio_in, ratio_out, stride, padding)
            global_out = int(channels_out * ratio_out)
            self.bn_l = nn.Identity() if ratio_out == 1 else nn.BatchNorm2d(channels_out - global_out)
            self.bn_g = nn.Identity() if ratio_out == 0 else nn.BatchNorm2d(global_out)
            self.act_l = nn.Identity() if ratio_out == 1 else nn.ReLU(True)
            self.act_g = nn.Identity() if ratio_out == 0 else nn.ReLU(True)

        def forward(self, x):
            local, spectral = self.ffc(x)
            return (self.act_l(self.bn_l(local)) if torch.is_tensor(local) else local,
                    self.act_g(self.bn_g(spectral)) if torch.is_tensor(spectral) else spectral)

    class Block(nn.Module):
        def __init__(self, channels):
            super().__init__()
            self.conv1 = FFC_BN_ACT(channels, channels, 3, .75, .75, padding=1)
            self.conv2 = FFC_BN_ACT(channels, channels, 3, .75, .75, padding=1)

        def forward(self, x):
            local, spectral = self.conv2(self.conv1(x))
            return x[0] + local, x[1] + spectral

    class Concat(nn.Module):
        def forward(self, x):
            return torch.cat([part for part in x if torch.is_tensor(part)], dim=1)

    class Generator(nn.Module):
        def __init__(self):
            super().__init__()
            layers = [nn.ReflectionPad2d(3), FFC_BN_ACT(4, 64, 7, 0, 0),
                      FFC_BN_ACT(64, 128, 3, 0, 0, stride=2, padding=1),
                      FFC_BN_ACT(128, 256, 3, 0, 0, stride=2, padding=1),
                      FFC_BN_ACT(256, 512, 3, 0, .75, stride=2, padding=1)]
            layers += [Block(512) for _ in range(18)] + [Concat()]
            for channels in (512, 256, 128):
                layers += [nn.ConvTranspose2d(channels, channels // 2, 3, stride=2, padding=1, output_padding=1),
                           nn.BatchNorm2d(channels // 2), nn.ReLU(True)]
            layers += [nn.ReflectionPad2d(3), nn.Conv2d(64, 3, 7), nn.Sigmoid()]
            self.model = nn.Sequential(*layers)

        def forward(self, image, mask):
            return self.model(torch.cat([image * (1 - mask), mask], dim=1))

    return Generator()


class Inpainter:
    def __init__(self, model_path, device="auto"):
        import torch
        path = Path(model_path)
        if not path.is_file():
            raise FileNotFoundError(f"Inpainting model not found: {path}")
        self.torch = torch
        self.device = "cuda" if device == "auto" and torch.cuda.is_available() else "cpu" if device == "auto" else device
        generator = build_generator(torch)
        state = torch.load(path, map_location="cpu", weights_only=True)["gen_state_dict"]
        generator.load_state_dict(state)
        self.generator = generator.eval().to(self.device)

    def inpaint(self, image, mask):
        """image HxWx3 uint8 (any channel order), mask HxW, nonzero = rebuild. Returns the image with masked pixels rebuilt."""
        import cv2
        torch = self.torch
        height, width = mask.shape
        scale = min(1.0, MAX_SIDE / max(height, width))
        work, work_mask = image, mask
        if scale < 1:
            size = (max(8, round(width * scale)), max(8, round(height * scale)))
            work, work_mask = cv2.resize(image, size, interpolation=cv2.INTER_AREA), cv2.resize(mask, size, interpolation=cv2.INTER_NEAREST)
        h, w = work_mask.shape
        pad_h, pad_w = -h % 8, -w % 8
        work = np.pad(work, ((0, pad_h), (0, pad_w), (0, 0)), mode="reflect")
        work_mask = np.pad(work_mask, ((0, pad_h), (0, pad_w)))
        with torch.inference_mode():
            pixels = torch.from_numpy(np.ascontiguousarray(work)).permute(2, 0, 1)[None].float().div(255).to(self.device)
            holes = torch.from_numpy((work_mask > 0).astype(np.float32))[None, None].to(self.device)
            result = self.generator(pixels, holes)[0].permute(1, 2, 0).mul(255).clamp(0, 255).byte().cpu().numpy()[:h, :w]
        if scale < 1:
            result = cv2.resize(result, (width, height), interpolation=cv2.INTER_CUBIC)
        return np.where(mask[..., None] > 0, result, image)

    def patches(self, image, boxes):
        """Rebuilds the art under each box (x, y, w, h); returns (x, y, patch) with patch the box's pixels."""
        height, width = image.shape[:2]
        out = []
        for x, y, w, h in boxes:
            x, y = max(0, x), max(0, y)
            w, h = min(w, width - x), min(h, height - y)
            if w < 2 or h < 2:
                continue
            reach = max(32, int(max(w, h) * CONTEXT))
            left, top = max(0, x - reach), max(0, y - reach)
            right, bottom = min(width, x + w + reach), min(height, y + h + reach)
            crop = image[top:bottom, left:right]
            mask = np.zeros(crop.shape[:2], np.uint8)
            mask[y - top:y - top + h, x - left:x - left + w] = 255
            rebuilt = self.inpaint(crop, mask)
            out.append((x, y, rebuilt[y - top:y - top + h, x - left:x - left + w]))
        return out
