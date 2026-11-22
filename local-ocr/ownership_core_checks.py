"""Literal checks for style ownership on halo-joined detector support."""
import cv2
import numpy as np
import ownership


def run():
    image = np.full((80, 220, 3), (45, 80, 110), np.uint8)
    expected = np.zeros((80, 220), np.uint8)
    for x in (20, 85, 150):
        expected[18:62, x-6:x+30] = 3
        expected[21:59, x-3:x+27] = 2
        expected[24:56, x:x+24] = 1
    for label, color in ((1, (230, 240, 250)), (2, (10, 40, 210)), (3, (180, 220, 20))):
        image[expected == label] = color
    probability = np.where(expected == 1, .70, np.where(expected > 0, .35, 0)).astype(np.float32)
    assert np.array_equal(ownership.ownership_mask(image, probability), expected)
    single = np.zeros_like(expected)
    for x in (20, 85, 150):
        single[24:56, x:x+24] = 1
    solid = np.full_like(image, (45, 80, 110))
    solid[single == 1] = (230, 240, 250)
    assert np.array_equal(ownership.ownership_mask(solid, np.float32(single) * .9), single)
    assert ownership.ownership_mask(image, np.minimum(probability, .699)) is None
    assert ownership.ownership_mask(image, np.full_like(probability, .9)) is None
    assert ownership.ownership_mask(image[:, 14:], probability[:, 14:]) is None
    assert ownership.ownership_mask(image[:, :140], probability[:, :140]) is None
    noise = np.random.default_rng(52).integers(0, 256, image.shape, np.uint8)
    assert ownership.ownership_mask(noise, probability) is None
    four = expected.copy()
    four[expected == 1] = 2
    four[expected == 2] = 3
    four[expected == 3] = 4
    for x in (20, 85, 150):
        four[27:53, x+3:x+21] = 1
    too_many = np.full_like(image, (45, 80, 110))
    for label, color in ((1, (255, 255, 255)), (2, (0, 0, 0)), (3, (0, 0, 255)), (4, (0, 255, 0))):
        too_many[four == label] = color
    assert ownership.ownership_mask(too_many, probability) is None
    distance = cv2.distanceTransform(1 - single, cv2.DIST_L2, cv2.DIST_MASK_PRECISE)
    halo = np.full_like(image, 40)
    halo[single == 1] = 240
    for step, value in ((1, 180), (2, 150), (3, 120), (4, 90), (5, 65)):
        halo[(distance >= step) & (distance < step + 1)] = value
    halo_expected = np.where((distance >= 1) & (distance < 6), 4, single).astype(np.uint8)
    halo_probability = np.where(single != 0, .9, np.where(halo_expected == 4, .5, 0)).astype(np.float32)
    assert np.array_equal(ownership.ownership_mask(halo, halo_probability), halo_expected)

    joined_fill = np.zeros((80, 100), np.uint8)
    for x in (10, 35, 60):
        joined_fill[24:56, x:x+16] = 1
    distance = cv2.distanceTransform(1 - joined_fill, cv2.DIST_L2, cv2.DIST_MASK_PRECISE)
    joined_image = np.full((80, 100, 3), 40, np.uint8)
    joined_image[joined_fill != 0] = 240
    for step, value in ((1, 180), (2, 150), (3, 120), (4, 90), (5, 65)):
        joined_image[(distance >= step) & (distance < step + 1)] = value
    joined_expected = np.where((distance >= 1) & (distance < 6), 4, joined_fill).astype(np.uint8)
    joined_probability = np.where(joined_fill != 0, .9, np.where(joined_expected == 4, .5, 0)).astype(np.float32)
    assert cv2.connectedComponents(np.uint8(joined_probability != 0))[0] == 2
    assert np.array_equal(ownership.ownership_mask(joined_image, joined_probability), joined_expected)
    # Three detector seeds on one flat artwork fragment do not prove a halo or three glyphs.
    fragment = np.full_like(joined_image, 40)
    fragment[24:56, 10:76] = 240
    fragment_probability = np.zeros_like(joined_probability)
    fragment_probability[24:56, 10:76] = .5
    for x in (10, 35, 60):
        fragment_probability[24:56, x:x+16] = .9
    assert ownership.ownership_mask(fragment, fragment_probability) is None
    assert ownership.ownership_mask(joined_image[:, 10:], joined_probability[:, 10:]) is None
    joined_noise = np.random.default_rng(91).integers(0, 256, joined_image.shape, np.uint8)
    assert ownership.ownership_mask(joined_noise, joined_probability) is None
    four_joined = joined_image.copy()
    for x in (10, 35, 60):
        four_joined[24:56, x:x+16] = (0, 255, 0)
        four_joined[26:54, x+2:x+14] = (0, 0, 255)
        four_joined[28:52, x+4:x+12] = (0, 0, 0)
        four_joined[30:50, x+6:x+10] = (255, 255, 255)
    assert ownership.ownership_mask(four_joined, joined_probability) is None
    # CIEDE2000 reference pair from the standard worked examples.
    assert abs(float(ownership.delta_e00(np.array([[[50, 2.6772, -79.7751]]]),
                                          np.array([50, 0, -82.7485]))[0, 0]) - 2.0425) < .0001
    mixed = np.full((100, 240, 3), 255, np.uint8)
    support = np.zeros((100, 240), np.float32)
    for x, color in zip((40, 100, 160), ((0, 0, 0), (0, 0, 255), (255, 0, 0))):
        mixed[30:70, x:x+20] = color
        support[30:70, x:x+20] = .9
    ink, reason = ownership.ink_plane(mixed, support, 40)
    assert reason is None and all(ink[40, x] == 1 for x in (45, 105, 165)) and ink[10, 10] == 0
    assert ownership.ink_plane(mixed, np.zeros_like(support), 40)[1] == 'ink:support'
    separated = np.uint8(np.concatenate((np.full(200, 10), np.full(200, 70))))
    overlapping = np.uint8(np.tile(np.arange(10, 71), 20))
    threshold, _ = cv2.threshold(separated, 0, 255, cv2.THRESH_BINARY | cv2.THRESH_OTSU)
    assert ownership.otsu_valley(separated, int(threshold))
    assert not ownership.otsu_valley(overlapping, 40)
    textured = np.full_like(mixed, 255)
    textured[::2, ::2] = 120
    textured[1::2, 1::2] = 120
    for x in (40, 100, 160):
        textured[30:70, x:x+20] = 0
    textured_ink, textured_reason = ownership.ink_plane(textured, support, 40)
    assert textured_reason is None and all(textured_ink[40, x] == 1 for x in (45, 105, 165))
    noisy = np.random.default_rng(12).integers(0, 256, mixed.shape, np.uint8)
    assert ownership.ink_plane(noisy, support, 40)[1] == 'ink:textured'
    print('PASS: eroded-core style ownership, layered, solid, joined halo, art, clipped and noisy cases')


if __name__ == '__main__':
    run()
