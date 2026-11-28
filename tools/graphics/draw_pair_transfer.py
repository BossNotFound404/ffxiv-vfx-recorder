"""Review one observed D3D11 draw and optionally test its RGB transfer on a second capture."""

import argparse
from dataclasses import dataclass
import json
from pathlib import Path
import re
from tempfile import TemporaryDirectory

import numpy as np

from check_rt0_heldout import fp16_rank
from draw_pair_selection import selected_ordinal
from export_rt0_draw import read_draw_row, rgb_blend_mode
from export_transmittance_over import rounding_interval
from pack_rt0_exr import write_rgb
from rt0_tile_bundle import open_rt0_tiles
from verify_tower_layers import digest


# Absolute uncertainty in transmittance. Distinguish amplification of FP16 output
# rounding from a small denominator that nevertheless yields a tight interval.
MAX_T_INTERVAL = 1 / 64
RAW_STEP_REFERENCE = 2
# One binary16 spacing at unit linear intensity, relative above reference white.
MAX_POINT_ERROR = float(np.finfo(np.float16).eps)
CONTROL_TYPES = ('unconfirmed-frame', 'controlled-fixture', 'private-frozen-replay')
BLEND_FIELDS = ('blendEnabled', 'srcBlend', 'dstBlend', 'blendOp', 'srcAlphaBlend',
                'dstAlphaBlend', 'alphaBlendOp', 'writeMask')
DRAW_FIELDS = ('drawOrdinal', 'type', 'elementCount', 'instances', 'firstElement', 'baseVertex', 'firstInstance')


class Unsupported(ValueError):
    """A recognizable capture supplies insufficient evidence for this operation."""


@dataclass
class Capture:
    record: dict
    row: dict
    crop: dict
    hashes: dict
    before: np.ndarray
    after: np.ndarray


def read_record(path):
    raw = path.read_bytes()
    record = json.loads(raw.decode('utf-8-sig'))
    if not isinstance(record, dict) or not isinstance(record.get('events'), list):
        raise ValueError('Expected a draw report with an event list.')
    return record, digest(raw)


def load_capture(path, record, source_hash, review):
    if record.get('api') != 'D3D11' or record.get('pixelCaptureMode') != 'draw_pair_rt0':
        raise Unsupported('Expected a D3D11 draw_pair_rt0 capture.')
    pair = record['drawPair']
    ordinal = selected_ordinal(record)
    if pair.get('requestedKey') is not None:
        review.update(requestedKey=pair['requestedKey'], keyMatchCount=pair['keyMatchCount'])
    review.update(drawOrdinal=ordinal, host=record['hostExecutable'], present=record['present'],
                  processId=record['processId'], identitySession=record['drawIdentitySession'])
    rows = record['events']
    selected = [row for row in rows if row.get('drawOrdinal') == ordinal]
    if len(selected) == 1 and 'pixelCapture' in selected[0]:
        cap = selected[0]['pixelCapture']
        w, h = cap.get('width'), cap.get('height')
        if type(w) is int and type(h) is int and min(w, h) > 0:
            review['totalPixels'] = w * h
    gaps = ('deferredDrawsObserved', 'detailRowsDropped', 'drawIdentityIncompleteRows',
            'indirectDrawsObserved', 'deferredSubmissionsObserved')
    if pair['status'] != 'captured':
        raise Unsupported(f"The native selected-draw capture reported {pair['status']}.")
    if (record['drawIdentityVersion'] != 1 or record['drawIdentityStatus'] != 'complete'
            or not re.fullmatch(r'[a-f0-9]{32}', record['drawIdentitySession'])
            or any(record[k] != 0 for k in gaps) or record['present'] <= 0
            or pair['directDrawOrdinalCaptured'] != ordinal
            or any(pair[k] is not True for k in ('ordinalObserved', 'selectionComplete', 'rt0MatchesEvent'))):
        raise Unsupported('The selected draw, frame coverage or RT0 identity is incomplete.')
    if (len(selected) != 1 or len(rows) != record['drawCount'] + record['drawIndexedCount']
            or any(r['sequence'] != i or r['drawOrdinal'] != i for i, r in enumerate(rows, 1))):
        raise ValueError('Detail rows contradict the complete direct draw ordinal coverage.')
    row = selected[0]
    cap, ident = row['pixelCapture'], row['identity']
    targets = [rt for rt in ident['renderTargets'] if rt['slot'] == 0]
    masks = ident['colorWriteMasks']
    if (ident['status'] != 'complete' or len(targets) != 1 or ident['vsId'] <= 0 or ident['psId'] <= 0
            or len(masks) != 8 or masks[0] != row['writeMask']
            or len(ident['psSrvs']) != row['boundPsViews']
            or len({srv['slot'] for srv in ident['psSrvs']}) != row['boundPsViews']):
        raise Unsupported('Incomplete or inconsistent selected shader/target identity.')
    rt = targets[0]
    rule = 'first_matching_session_draw_key' if pair.get('requestedKey') is not None else 'requested_direct_draw_ordinal'
    if (cap['stage'] != 'draw_rt0_before_after' or cap['captureRule'] != rule
            or cap['identityResourceId'] <= 0 or cap['identityViewId'] <= 0
            or (rt['resourceId'], rt['viewId'], rt['firstMip'], rt['firstSlice'], rt['width'], rt['height'],
                rt['viewFormat'], rt['resourceFormat'], rt['sampleCount']) !=
               (cap['identityResourceId'], cap['identityViewId'], cap['mipSlice'], cap['arraySlice'],
                cap['targetWidth'], cap['targetHeight'], cap['viewFormat'], cap['resourceFormat'], cap['sampleCount'])):
        raise Unsupported('Captured RT0 view, resource or subresource differs from the selected draw.')
    if (cap['status'] != 'captured' or cap['forwarded'] is not True or cap['rtIndex'] != 0
            or cap['viewFormat'] != 10 or cap['resourceFormat'] not in (9, 10)
            or cap['sampleCount'] != 1 or cap['layout'] != 'rgba16f' or cap['srgb'] is not False):
        raise Unsupported('This operation requires a forwarded, single-sample, linear RGBA16F RT0 pair.')
    for side in ('before', 'after'):
        if cap[f'{side}File'] != f'{path.name}.draw-{ordinal}.{side}.rgba16f':
            raise ValueError('Plane filename does not belong to this report, ordinal and stage.')
    review['blend'] = {key: row[key] for key in BLEND_FIELDS}
    review['identity'] = {key: ident[key] for key in ('vsId', 'psId')}
    review['identity'].update(rt0ResourceId=rt['resourceId'], rt0ViewId=rt['viewId'])
    try:
        mode = rgb_blend_mode(row)
    except ValueError as exc:
        raise Unsupported(str(exc)) from exc
    if (mode != 'source-over' or (row['srcBlend'], row['dstBlend']) != (5, 6)
            or row['writeMask'] != 15 or row['srcAlphaBlend'] not in (1, 2)
            or (row['dstAlphaBlend'], row['alphaBlendOp']) != (6, 1)):
        raise Unsupported('Expected RGBA writes, SRC_ALPHA/INV_SRC_ALPHA RGB and ZERO or ONE/INV_SRC_ALPHA alpha with ADD.')
    with open_rt0_tiles(path, record) as tiles:
        try:
            frames, hashes, crop = read_draw_row(path, row, source_hash, tiles, record.get('captureExtent', 'center_crop'))
        except ValueError as exc:
            if 'FP16 saturation boundary' in str(exc):
                raise Unsupported(str(exc)) from exc
            raise
    review.update(crop=crop, inputSha256=hashes)
    return Capture(record, row, crop, hashes, *frames)


def stripes(height):
    for start in range(0, height, 64):
        yield slice(start, start + 64)


def alpha_after(t, input_alpha, one):
    return 1 + (input_alpha - 1) * t if one else input_alpha * t


def compatible_operator(ref_before, ref_after, held_before, held_after, one, adjacent):
    """Check existence of a common T/E across two observations with closed FP16 output intervals."""
    # Eliminating E gives Cout2 - Cout1 = (Bin2 - Bin1)*T independently for R/G/B.
    # Intersect all five constraints with the same physical T in [0,1]. A zero
    # multiplier contributes no bound when its measured output interval includes zero.
    low_t = np.zeros(len(ref_before))
    high_t = np.ones(len(ref_before))
    consistent = np.ones(len(ref_before), dtype=bool)

    def constrain(factor, low, high):
        nonlocal low_t, high_t, consistent
        moving = factor != 0
        safe = np.where(moving, factor, 1.)
        left, right = low / safe, high / safe
        low_t = np.maximum(low_t, np.where(moving, np.minimum(left, right), -np.inf))
        high_t = np.minimum(high_t, np.where(moving, np.maximum(left, right), np.inf))
        consistent &= moving | ((low <= 0) & (high >= 0))

    def bounds(values):
        low, high = rounding_interval(values)
        if adjacent:
            return values + 2 * (low-values), values + 2 * (high-values)
        return low, high

    rl, rh = bounds(ref_after)
    hl, hh = bounds(held_after)
    for background, lo, hi in [(ref_before, rl, rh), (held_before, hl, hh)]:
        if one:
            constrain(1 - background[:, 3], 1 - hi[:, 3], 1 - lo[:, 3])
        else:
            constrain(background[:, 3], lo[:, 3], hi[:, 3])
    for channel in range(3):
        constrain(held_before[:, channel] - ref_before[:, channel],
                  hl[:, channel] - rh[:, channel], hh[:, channel] - rl[:, channel])
    zero_coverage_possible = (np.all((rl[:, :3] <= ref_before[:, :3]) & (ref_before[:, :3] <= rh[:, :3]), axis=1)
                              & np.all((hl[:, :3] <= held_before[:, :3]) & (held_before[:, :3] <= hh[:, :3]), axis=1))
    return consistent & (low_t <= high_t) & ((low_t < 1) | zero_coverage_possible)


def recover(capture):
    before, after = capture.before, capture.after
    one = capture.row['srcAlphaBlend'] == 2
    shape = before.shape[:2]
    t = np.full(shape, np.nan, dtype=np.float32)
    e = np.full((*shape, 3), np.nan, dtype=np.float32)
    totals = {}
    peak_width = 0.0
    for rows in stripes(shape[0]):
        b, a = before[rows], after[rows]
        ba, aa = b[..., 3], a[..., 3]
        denom, numer = (1 - ba, 1 - aa) if one else (ba, aa)
        norm = (ba >= 0) & (ba <= 1) & (aa >= 0) & (aa <= 1)
        regular = norm & (denom > 0)
        lower, upper = rounding_interval(aa)
        low_num, high_num = (1 - upper, 1 - lower) if one else (lower, upper)
        safe_den = np.where(regular, denom, 1.)
        lo, hi = np.maximum(0, low_num / safe_den), np.minimum(1, high_num / safe_den)
        width = hi - lo
        estimate = (numer / safe_den).astype(np.float32)
        consistent = (lo <= estimate) & (estimate <= hi)
        conditioned = regular & consistent & (width <= MAX_T_INTERVAL)
        delta = np.any(b[..., :3] != a[..., :3], axis=2)
        # A true near-zero opacity may round the output alpha back to its input.
        # In that case changing color precludes claiming exactly zero opacity.
        ambiguous = conditioned & (estimate == 1) & delta
        emission = (a[..., :3] - b[..., :3] * estimate[..., None]).astype(np.float32)
        round_rgb = (b[..., :3] * estimate[..., None] + emission).astype(np.float16)
        round_a = alpha_after(estimate.astype(np.float64), ba, one).astype(np.float16)
        exact = (np.all(round_rgb.view(np.uint16) == a[..., :3].astype(np.float16).view(np.uint16), axis=2)
                 & (round_a.view(np.uint16) == aa.astype(np.float16).view(np.uint16)))
        valid = conditioned & ~ambiguous & exact
        t[rows][valid], e[rows][valid] = estimate[valid], emission[valid]
        peak_width = max(peak_width, float(width[valid].max(initial=0)))
        counts = {
            'valid': valid.sum(), 'alphaOutsideNormalizedRange': (~norm).sum(),
            'singularDenominator': (norm & (denom == 0)).sum(),
            'singularWithUnchangedRgb': (norm & (denom == 0) & ~delta).sum(),
            'singularWithChangedRgb': (norm & (denom == 0) & delta).sum(),
            'inconsistentAlphaEquation': (regular & ~consistent).sum(),
            'illConditioned': (regular & consistent & (width > MAX_T_INTERVAL)).sum(),
            'ambiguousNearZeroCoverage': ambiguous.sum(),
            'failedFloat32RoundTrip': (conditioned & ~ambiguous & ~exact).sum(),
            'observedRgbChanged': delta.sum(), 'validWithChangedRgb': (valid & delta).sum(),
            'negativeEmissionChannels': (emission[valid] < 0).sum(),
        }
        for key, count in counts.items():
            totals[key] = totals.get(key, 0) + int(count)
    totals.update(maxValidTransmittanceIntervalWidth=peak_width if totals['valid'] else None,
                  maxAcceptedTransmittanceIntervalWidth=MAX_T_INTERVAL,
                  alphaEquation='1+(inputAlpha-1)*T' if one else 'inputAlpha*T',
                  precision='Representative float32 T/E from stored FP16 RGBA. The T interval uses nearest-FP16 output rounding and exact stored input alpha, intersected with [0,1].')
    return t, e, totals


def compare_held(primary, held, t, e, control, details):
    details.update(control=control, rawStepReference=RAW_STEP_REFERENCE, maxNormalizedPointErrorAllowed=MAX_POINT_ERROR,
                   acceptance='The unchanged primary coefficients must predict every held-out RGBA component to abs(error) <= (1/1024)*max(1,abs(observed)). In addition, one common normalized T and signed RGB E must satisfy both captures with output intervals of one adjacent FP16 value in either direction and exact stored inputs. The nearest-rounding and raw FP16 step counts are diagnostic.',
                   provenance='Matching native identities check draw selection. Frozen state and independent rendering are caller declarations.')
    keys = ('hostExecutable', 'processId', 'drawIdentitySession')
    same_state = (all(primary.record[k] == held.record[k] for k in keys) and primary.crop == held.crop
                  and primary.row['identity'] == held.row['identity']
                  and all(primary.row.get(k) == held.row.get(k) for k in DRAW_FIELDS + BLEND_FIELDS))
    if not same_state:
        details.update(status='inconclusive', reason='Session, draw identity, geometry or blend differs.')
        return
    if (primary.record['present'] == held.record['present'] or
            set(primary.hashes.values()).intersection(held.hashes.values())):
        details.update(status='inconclusive', reason='Distinct presents and disjoint native report/plane hashes are required.')
        return
    changed_count = support_count = tested = outliers = invalid = 0
    nearest_outliers = point_outliers = fixed_outliers = inconsistent = 0
    max_normalized = 0.0
    max_rgb = max_alpha = 0
    minimum, maximum = np.full(3, np.inf), np.full(3, -np.inf)
    support_errors = []
    one = primary.row['srcAlphaBlend'] == 2
    for rows in stripes(t.shape[0]):
        b, a = held.before[rows], held.after[rows]
        valid = np.isfinite(t[rows])
        # Count all observed changes, including any support that appears only on the held-out frame.
        support = (np.any(primary.before[rows] != primary.after[rows], axis=2) | np.any(a != b, axis=2))
        changed = np.any(b[..., :3] != primary.before[rows, ..., :3], axis=2)
        selected = support & changed & valid
        changed_count += int(selected.sum())
        support_count += int(support.sum())
        if np.any(selected):
            samples = b[..., :3][selected]
            minimum, maximum = np.minimum(minimum, samples.min(axis=0)), np.maximum(maximum, samples.max(axis=0))
        old, observed = b[valid], a[valid]
        ref_b, ref_a = primary.before[rows][valid], primary.after[rows][valid]
        trans, emit = t[rows][valid].astype(np.float64), e[rows][valid]
        prediction = np.column_stack((old[:, :3] * trans[:, None] + emit, alpha_after(trans, old[:, 3], one)))
        with np.errstate(over='ignore'):
            result = prediction.astype(np.float16)
        steps = abs(fp16_rank(result) - fp16_rank(observed.astype(np.float16)))
        nonfinite = ~np.isfinite(result).all(axis=1)
        point_outliers += int((np.any(steps > RAW_STEP_REFERENCE, axis=1) | nonfinite).sum())
        normalized = np.abs(prediction - observed) / np.maximum(1., np.abs(observed))
        max_normalized = max(max_normalized, float(normalized.max(initial=0)))
        point_failed = np.any(normalized > MAX_POINT_ERROR, axis=1) | nonfinite
        incompatible = ~compatible_operator(ref_b, ref_a, old, observed, one, adjacent=True)
        fixed_outliers += int(point_failed.sum())
        inconsistent += int(incompatible.sum())
        outliers += int((point_failed | incompatible).sum())
        nearest_outliers += int((~compatible_operator(ref_b, ref_a, old, observed, one, adjacent=False) | nonfinite).sum())
        support_errors.append(np.abs(prediction[:, :3] - observed[:, :3]).max(axis=1)[support[valid]])
        tested += len(result)
        invalid += int((support & ~valid).sum())
        max_rgb = max(max_rgb, int(steps[:, :3].max(initial=0)))
        max_alpha = max(max_alpha, int(steps[:, 3].max(initial=0)))
    errors = np.concatenate(support_errors)
    details.update(testedPixels=tested, observedSupportPixels=support_count, untestedSupportPixels=invalid,
                   changedBackgroundPixelsOnValidSupport=changed_count, outlierPixels=outliers,
                   fixedPredictionOutlierPixels=fixed_outliers, incompatibleCommonTransferPixels=inconsistent,
                   maxNormalizedPointError=max_normalized,
                   nearestRoundingOutlierPixels=nearest_outliers, pointPredictionAboveTwoStepsPixels=point_outliers,
                   p95MaxChannelAbsRgbErrorOnSupport=float(np.quantile(errors, .95)) if errors.size else None,
                   maxAbsRgbErrorOnSupport=float(errors.max()) if errors.size else None,
                   maxRgbFp16Steps=max_rgb, maxAlphaFp16Steps=max_alpha)
    if control == 'unconfirmed-frame':
        details.update(status='unconfirmed', reason='The still-frame control was not established.')
    elif outliers:
        details.update(status='failed', reason='The independent observation exceeded the fixed prediction tolerance or contradicted a common transfer within the FP16 allowance.')
    elif not changed_count or not np.any(maximum > minimum) or tested != t.size:
        details.update(status='inconclusive', reason='The control needs a complete fit and a spatially varying changed background on observed draw support.')
    else:
        details.update(status='matched_tested_background', reason='The primary coefficients predicted this independent frozen-draw observation within the fixed tolerance. Both observations are consistent with a common transfer within the FP16 allowance.')


def review_draw(report, out, heldout_report=None, control='unconfirmed-frame'):
    if control not in CONTROL_TYPES or (control != 'unconfirmed-frame' and heldout_report is None):
        raise ValueError('A declared control requires a held-out report.')
    report, out = report.resolve(strict=True), out.resolve()
    if out.exists():
        raise FileExistsError('Choose a new review output directory.')
    record, source_hash = read_record(report)
    result = {'schema': 'draw-pair-review-v1', 'status': 'unsupported', 'reason': '', 'sourceSha256': source_hash,
              'sourceReport': report.name, 'validPixels': 0, 'totalPixels': 0, 'outputSha256': {},
              'heldOut': {'status': 'untested'}, 'scope': 'One selected draw on its measured pre-postprocessing RT0 crop.',
              'composition': 'RGB = backgroundRGB * 01-multiply.exr + 02-add.exr; signed linear float32 EXRs.'}
    out.parent.mkdir(parents=True, exist_ok=True)
    with TemporaryDirectory(dir=out.parent) as scratch:
        stage = Path(scratch) / 'review'
        stage.mkdir()
        try:
            primary = load_capture(report, record, source_hash, result)
        except Unsupported as exc:
            result['reason'] = str(exc)
        else:
            t, e, metrics = recover(primary)
            valid = metrics['valid']
            status = 'complete' if valid == t.size else ('partial' if valid else 'unsupported')
            result.update(status=status, validPixels=valid, totalPixels=int(t.size), recovery=metrics,
                          sameBackground={'exactFp16RgbaPixels': valid, 'testedPixels': valid},
                          reason={'complete': 'Every measured pixel has a bounded fit and reconstructs the original FP16 RGBA.',
                                  'partial': 'Only the reported valid pixels have a bounded, reconstructible fit. Other pixels remain unknown.',
                                  'unsupported': 'No pixel has a bounded, reconstructible fit.'}[status])
            if heldout_report is not None:
                other = heldout_report.resolve(strict=True)
                observed, other_hash = read_record(other)
                details = {'sourceReport': other.name, 'sourceSha256': other_hash, 'control': control}
                result['heldOut'] = details
                try:
                    held = load_capture(other, observed, other_hash, details)
                except Unsupported as exc:
                    details.update(status='inconclusive', reason=str(exc))
                else:
                    compare_held(primary, held, t, e, control, details)
                if details['status'] == 'failed':
                    result.update(status='unsupported', reason='A controlled, independent observation rejected these transfer coefficients.')
            if result['status'] == 'complete':
                for name, values in [('01-multiply.exr', np.repeat(t[..., None], 3, axis=2)), ('02-add.exr', e)]:
                    write_rgb(stage / name, values)
                    result['outputSha256'][name] = digest((stage / name).read_bytes())
                result['sameBackground']['losslessExrReadback'] = True
        (stage / 'review.json').write_text(json.dumps(result, indent=2, allow_nan=False) + '\n', encoding='utf-8')
        if out.exists():
            raise FileExistsError('Review output directory already exists.')
        stage.rename(out)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('report', type=Path)
    parser.add_argument('-o', '--output', required=True, type=Path, help='New review directory')
    parser.add_argument('--heldout-report', type=Path, help='Distinct native pair for the same controlled draw')
    parser.add_argument('--control', choices=CONTROL_TYPES, default='unconfirmed-frame')
    args = parser.parse_args()
    try:
        result = review_draw(args.report, args.output, args.heldout_report, args.control)
    except (KeyError, IndexError, OSError, TypeError, ValueError) as exc:
        parser.exit(1, f'Draw review failed: {exc}\n')
    print(f"{result['status']} ({result['validPixels']}/{result['totalPixels']}): {result['reason']}")


if __name__ == '__main__':
    main()
