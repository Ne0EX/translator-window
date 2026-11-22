"""Transient, bounded lettering layers from the detector's segmentation head."""
import cv2
import numpy as np


REGION_PIXELS = 262_144
FRAME_PIXELS = 1_048_576


def hysteresis(probability):
    if probability.ndim != 2 or probability.size > REGION_PIXELS or not np.isfinite(probability).all():
        return None
    count, components = cv2.connectedComponents(np.uint8(probability >= .35))
    seeded = np.zeros(count, bool)
    seeded[np.unique(components[probability >= .70])] = True
    seeded[0] = False
    return np.uint8(seeded[components])


def touches_edge(mask):
    return bool(mask[0].any() or mask[-1].any() or mask[:, 0].any() or mask[:, -1].any())


def cluster_layers(lab, support, count, core=None):
    pixels = lab[support != 0]
    training = lab[core != 0] if core is not None else pixels
    if not len(training):
        return None
    sample = training[::max(1, len(training) // 16_384)].copy()
    centers = [sample[len(sample) // 2]]
    for _ in range(1, count):
        distance = np.min([np.sum((sample - center) ** 2, axis=1) for center in centers], axis=0)
        if distance.max() < 1:
            break
        centers.append(sample[distance.argmax()])
    initial = np.argmin(np.asarray([np.sum((sample - center) ** 2, axis=1) for center in centers]), axis=0)
    _, _, centers = cv2.kmeans(sample, len(centers), initial.astype(np.int32),
                              (cv2.TERM_CRITERIA_EPS | cv2.TERM_CRITERIA_MAX_ITER, 30, .05),
                              1, cv2.KMEANS_USE_INITIAL_LABELS)
    distances = np.asarray([np.sum((pixels - center) ** 2, axis=1) for center in centers])
    nearest = distances.argmin(axis=0)
    if np.percentile(np.sqrt(distances.min(axis=0)), 90) > 10:
        return None
    plane = np.zeros(support.shape, np.uint8)
    plane[support != 0] = nearest + 1
    contacts = np.zeros((len(centers) + 1, len(centers) + 1), np.int64)
    for a, b in ((plane[1:], plane[:-1]), (plane[:, 1:], plane[:, :-1])):
        changed = a != b
        np.add.at(contacts, (a[changed], b[changed]), 1)
        np.add.at(contacts, (b[changed], a[changed]), 1)
    perimeter = contacts.sum(axis=1)
    depths = np.full(len(centers) + 1, -1, int)
    depths[0] = -2
    depths[1:][contacts[1:, 0] >= perimeter[1:] * .1] = 0
    for depth in range(len(centers)):
        for index in np.flatnonzero(depths == -1):
            adjacent = contacts[index] >= np.minimum(perimeter[index], perimeter) * .1
            adjacent[0] = False
            if np.any(adjacent & (depths == depth)):
                depths[index] = depth + 1
    if (depths[1:] < 0).any():
        return None
    layer_count = int(depths.max() + 1)
    layers = np.zeros_like(plane)
    for index in range(1, len(centers) + 1):
        layers[plane == index] = layer_count - depths[index]
    for layer in range(1, layer_count + 1):
        mask = layers == layer
        boundary, allowed = 0, 0
        for a, b in ((layers[1:], layers[:-1]), (layers[:, 1:], layers[:, :-1])):
            for own, other in ((a, b), (b, a)):
                edge = (own == layer) & (other != layer)
                boundary += int(edge.sum())
                valid = ((other == layer - 1) & (layer > 1)) | (other == layer + 1)
                if layer == layer_count:
                    valid |= other == 0
                allowed += int((edge & valid).sum())
        if not boundary or allowed < boundary * .9:
            return None
        # Colour gradients can split one layer into several clusters; noise cannot.
        if len(np.unique(plane[mask])) > 1:
            differences = []
            for a, b, valid in ((lab[1:], lab[:-1], mask[1:] & mask[:-1]),
                                (lab[:, 1:], lab[:, :-1], mask[:, 1:] & mask[:, :-1])):
                differences.extend(np.linalg.norm(a[valid] - b[valid], axis=1))
            if not differences or np.percentile(differences, 90) > 12:
                return None
    return layers


def soft_halo(lab, layers, hard_count):
    hard = np.uint8((layers > 0) & (layers <= hard_count))
    halo = layers > hard_count
    if not halo.any():
        return False
    distance = cv2.distanceTransform(1 - hard, cv2.DIST_L2, cv2.DIST_MASK_PRECISE)
    outside = cv2.dilate(np.uint8(layers > 0), np.ones((3, 3), np.uint8)) != 0
    ground = lab[outside & (layers == 0)]
    if len(ground) < 16:
        return False
    background = np.median(ground, axis=0)
    if np.percentile(np.linalg.norm(ground - background, axis=1), 90) > 8:
        return False
    rings = [np.median(lab[halo & (distance >= step) & (distance < step + 1)], axis=0)
             for step in range(1, int(distance[halo].max()) + 1)
             if np.count_nonzero(halo & (distance >= step) & (distance < step + 1)) >= 8]
    if len(rings) < 3:
        return False
    direction = rings[0] - background
    magnitude = float(direction @ direction)
    if magnitude < 100:
        return False
    alpha = [(color - background) @ direction / magnitude for color in rings]
    residual = [np.linalg.norm(color - background - value * direction) for color, value in zip(rings, alpha)]
    return bool(max(residual) < 8 and alpha[-1] < alpha[0] - .15
                and all(a >= b - .03 for a, b in zip(alpha, alpha[1:])))


def ownership_mask(image, probability):
    height, width = image.shape[:2]
    if min(height, width) < 3 or height * width > REGION_PIXELS or probability.shape != (height, width):
        return None
    support = hysteresis(probability)
    if support is None or support.mean() > .7 or touches_edge(support):
        return None
    count, _, stats, _ = cv2.connectedComponentsWithStats(support)
    joined = count < 4 or np.count_nonzero(stats[1:, cv2.CC_STAT_AREA] >= 9) < 3
    if joined:
        # A faint halo can join otherwise independently seeded glyphs.
        seeds = np.uint8((probability >= .70) & (support != 0))
        count, _, stats, _ = cv2.connectedComponentsWithStats(seeds)
        if count < 4 or np.count_nonzero(stats[1:, cv2.CC_STAT_AREA] >= 9) < 3:
            return None
    core = cv2.erode(support, np.ones((3, 3), np.uint8))
    if not core.any():
        return None
    lab = cv2.cvtColor(image.astype(np.float32) / 255, cv2.COLOR_BGR2LAB)
    for training in (core, None):
        for count in range(2, 6):
            layers = cluster_layers(lab, support, count, training)
            if layers is None:
                continue
            layer_count = int(layers.max())
            for hard_count in range(1, min(3, layer_count - 1) + 1):
                if soft_halo(lab, layers, hard_count):
                    if joined:
                        hard = np.uint8((layers > 0) & (layers <= hard_count))
                        count_hard, _, hard_stats, _ = cv2.connectedComponentsWithStats(hard)
                        if count_hard < 4 or np.count_nonzero(hard_stats[1:, cv2.CC_STAT_AREA] >= 9) < 3:
                            continue
                    layers[layers > hard_count] = 4
                    return layers
            if layer_count <= 3:
                if not joined:
                    return layers
                continue
            return None
    return None


def delta_e00(lab, reference):
    """CIEDE2000 distance from one Lab colour, vectorized over the crop."""
    l1, a1, b1 = np.moveaxis(lab, -1, 0)
    l2, a2, b2 = reference
    c1, c2 = np.hypot(a1, b1), np.hypot(a2, b2)
    mean_c = (c1 + c2) / 2
    g = .5 * (1 - np.sqrt(mean_c ** 7 / (mean_c ** 7 + 25 ** 7)))
    ap1, ap2 = (1 + g) * a1, (1 + g) * a2
    cp1, cp2 = np.hypot(ap1, b1), np.hypot(ap2, b2)
    h1 = np.degrees(np.arctan2(b1, ap1)) % 360
    h2 = np.degrees(np.arctan2(b2, ap2)) % 360
    dh = h2 - h1
    dh = np.where(cp1 * cp2 == 0, 0, np.where(dh > 180, dh - 360, np.where(dh < -180, dh + 360, dh)))
    dl, dc = l2 - l1, cp2 - cp1
    dh_term = 2 * np.sqrt(cp1 * cp2) * np.sin(np.radians(dh / 2))
    mean_l, mean_cp = (l1 + l2) / 2, (cp1 + cp2) / 2
    mean_h = np.where(cp1 * cp2 == 0, h1 + h2,
                      np.where(np.abs(h1 - h2) <= 180, (h1 + h2) / 2,
                               np.where(h1 + h2 < 360, (h1 + h2 + 360) / 2, (h1 + h2 - 360) / 2)))
    t = (1 - .17 * np.cos(np.radians(mean_h - 30)) + .24 * np.cos(np.radians(2 * mean_h))
         + .32 * np.cos(np.radians(3 * mean_h + 6)) - .20 * np.cos(np.radians(4 * mean_h - 63)))
    sl = 1 + .015 * (mean_l - 50) ** 2 / np.sqrt(20 + (mean_l - 50) ** 2)
    sc, sh = 1 + .045 * mean_cp, 1 + .015 * mean_cp * t
    rt = -2 * np.sqrt(mean_cp ** 7 / (mean_cp ** 7 + 25 ** 7)) * np.sin(
        np.radians(60 * np.exp(-((mean_h - 275) / 25) ** 2)))
    dl, dc, dh_term = dl / sl, dc / sc, dh_term / sh
    return np.sqrt(np.maximum(0, dl * dl + dc * dc + dh_term * dh_term + rt * dc * dh_term))


def otsu_valley(values, threshold):
    counts = np.bincount(values, minlength=256).astype(np.float64)
    low = int(np.argmax(counts[:threshold + 1]))
    high = threshold + 1 + int(np.argmax(counts[threshold + 1:]))
    histogram = np.convolve(counts, np.ones(5) / 5, mode='same')
    peak = min(histogram[low], histogram[high])
    return peak > 0 and 1 - histogram[low:high + 1].min() / peak >= .6


def ink_plane(image, probability, letter_height, protected=None):
    """Contrast-only ink evidence; return a reason whenever evidence is insufficient."""
    support = hysteresis(probability)
    if support is None or not support.any() or support.mean() > .7 or touches_edge(support):
        return None, 'ink:support'
    radius = max(2, int(np.ceil(.1 * letter_height)))
    support = cv2.dilate(support, cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * radius + 1, 2 * radius + 1)))
    if touches_edge(support):
        return None, 'ink:clipped'
    distance = cv2.distanceTransform(1 - support, cv2.DIST_L2, cv2.DIST_MASK_PRECISE)
    ring = (distance >= 3) & (distance <= 6)
    if protected is not None:
        support[protected != 0] = 0
        ring &= protected == 0
    if np.count_nonzero(ring) < 16:
        return None, 'ink:ground'
    lab = cv2.cvtColor(image.astype(np.float32) / 255, cv2.COLOR_BGR2LAB).astype(np.float64)
    ground = np.median(lab[ring], axis=0)
    # Only the support and its ground ring are read; skip CIEDE2000 on the rest of the crop.
    difference = np.zeros(lab.shape[:2])
    used = (support != 0) | ring
    difference[used] = delta_e00(lab[used], ground)
    cut = 20.0
    if np.percentile(difference[ring], 90) > 12:
        values = np.uint8(np.clip(np.rint(difference[support != 0]), 0, 255))
        otsu, _ = cv2.threshold(values, 0, 255, cv2.THRESH_BINARY | cv2.THRESH_OTSU)
        if otsu >= 255 or not len(values[values <= otsu]) or not len(values[values > otsu]):
            return None, 'ink:textured'
        if not otsu_valley(values, int(otsu)):
            return None, 'ink:textured'
        cut = max(cut, otsu)
    ink = np.uint8((support != 0) & (difference >= cut))
    return (ink, None) if ink.any() else (None, 'ink:contrast')
