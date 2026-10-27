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
