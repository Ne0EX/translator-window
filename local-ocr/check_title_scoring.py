"""Offline contract for teacher-forced title scoring."""
import numpy as np

from onnx_recognizer import OnnxMangaRecognizer


class Encoder:
    def run(self, outputs, inputs):
        assert outputs is None and inputs['pixel_values'].shape == (1, 3, 224, 224)
        return [np.zeros((1, 2, 3), dtype=np.float32)]


class DecoderInit:
    def run(self, outputs, inputs):
        assert outputs is None
        ids = inputs['input_ids']
        assert ids.shape == (4, 1) and np.all(ids == 2)
        logits = np.zeros((4, 1, 8), dtype=np.float32)
        logits[:, :, 2] = 2
        return [logits, np.array([0])]


class DecoderWithPast:
    def run(self, outputs, inputs):
        assert outputs is None
        ids = inputs['input_ids']
        assert ids.shape == (4, 1) and np.all(ids == ids[0])
        assert np.array_equal(inputs['beam_indices'], np.arange(4))
        depth = int(inputs['past'][0])
        # The real generation emits a second CLS before the first character.
        assert (depth == 0 and ids[0, 0] == 2) or (depth > 0 and ids[0, 0] > 4)
        next_token = {2: 5, 5: 6, 6: 3}[int(ids[0, 0])]
        logits = np.zeros((4, 1, 8), dtype=np.float32)
        logits[:, :, next_token] = 2
        return [logits, np.array([depth + 1])]


def main():
    recognizer = OnnxMangaRecognizer.__new__(OnnxMangaRecognizer)
    recognizer.vocab = ['[PAD]', '[UNK]', '[CLS]', '[SEP]', '[MASK]', 'あ', 'い', 'う']
    recognizer.encoder, recognizer.decoder_init = Encoder(), DecoderInit()
    recognizer.decoder_with_past = DecoderWithPast()
    recognizer.past_names = ['past']
    recognizer._pixels = lambda images: np.zeros((len(images), 3, 224, 224), dtype=np.float32)
    recognizer.using_cuda = False
    recognizer.allow_cpu_fallback = True
    values = recognizer.score_candidates(object(), ['あい', 'あ', '違', ''])
    expected = 2 - np.log(np.exp(2) + 7)
    assert np.allclose(values[0], expected) and np.allclose(values[1], expected - 2 / 3), values
    assert values[2:] == [None, None], values
    try:
        recognizer.score_candidates(object(), ['あ'] * 10)
    except ValueError:
        pass
    else:
        raise AssertionError('unbounded candidate list accepted')

    calls = []
    recognizer.using_cuda = True
    def fail_then_score(image, encoded):
        calls.append(recognizer.using_cuda)
        if recognizer.using_cuda:
            raise RuntimeError('simulated CUDA failure')
        return [0.0]
    recognizer._score_candidates = fail_then_score
    recognizer._open_sessions = lambda providers: setattr(recognizer, 'using_cuda', False)
    assert recognizer.score_candidates(object(), ['あ']) == [0.0] and calls == [True, False]
    print('PASS: teacher-forced token mean, unknowns, bounds, and CUDA fallback')


if __name__ == '__main__':
    main()
