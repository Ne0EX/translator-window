"""Literal CPU-only check for the worker's BGR/LaMa RGB boundary."""
import contextlib

import numpy as np

from inpainter import Inpainter


class Tensor:
    def __init__(self, array): self.array = np.asarray(array)
    def permute(self, *order): return Tensor(self.array.transpose(order))
    def __getitem__(self, key): return Tensor(self.array[key])
    def float(self): return Tensor(self.array.astype(np.float32))
    def div(self, value): return Tensor(self.array / value)
    def to(self, _): return self
    def mul(self, value): return Tensor(self.array * value)
    def clamp(self, low, high): return Tensor(np.clip(self.array, low, high))
    def byte(self): return Tensor(self.array.astype(np.uint8))
    def cpu(self): return self
    def numpy(self): return self.array


class FakeTorch:
    from_numpy = staticmethod(Tensor)
    inference_mode = staticmethod(contextlib.nullcontext)


def check_inpainter_channels():
    model = Inpainter.__new__(Inpainter)
    model.torch, model.device = FakeTorch(), 'cpu'

    def generator(pixels, holes):
        np.testing.assert_allclose(pixels.array[0, :, 2, 3], [210/255, 80/255, 20/255])
        assert holes.array[0, 0, 2, 3] == 1
        result = np.empty_like(pixels.array)
        result[:, 0], result[:, 1], result[:, 2] = 0.8, 0.4, 0.2
        return Tensor(result)

    model.generator = generator
    source = np.full((8, 8, 3), [20, 80, 210], dtype=np.uint8)
    mask = np.zeros((8, 8), dtype=np.uint8)
    mask[2, 3] = 255
    result = model.inpaint(source, mask)
    assert result[2, 3].tolist() == [51, 102, 204]
    assert result[2, 4].tolist() == [20, 80, 210]


if __name__ == '__main__':
    check_inpainter_channels()
    print('PASS LaMa receives RGB and returns BGR; outside-hole pixels unchanged.')
