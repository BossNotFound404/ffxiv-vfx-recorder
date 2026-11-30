"""Produce or independently audit a private-replay fixed-alpha RGB transfer receipt."""

import argparse
from hashlib import sha256, shake_256
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
from tempfile import TemporaryDirectory

import numpy as np
import OpenEXR

from check_rgb_affine import check_controls
from draw_pair_selection import selected_ordinal
from pack_rt0_exr import write_rgb


SCHEMA = 'private-frozen-packet-check-v1'
POLICY = 'reflected-bound-immutable-textures-v1'
PLATES = ('black', 'white', 'gray', 'green', 'pattern', 'pattern-before', 'terrain', 'terrain-before', 'original')
CONTROL_FILES = {'result.json', *(f'{name}.rgba16f' for name in PLATES)}
POINT_TOLERANCE = float(np.finfo(np.float16).eps)
MAX_PACKET = 160 * 1024**2


def require(ok, message):
    if not ok:
        raise ValueError(message)


def hash_file(path):
    with path.open('rb') as stream:
        digest = sha256()
        for chunk in iter(lambda: stream.read(1024**2), b''):
            digest.update(chunk)
    return digest.hexdigest()


def checked_file(path, expected):
    require(isinstance(expected, str) and re.fullmatch('[0-9a-f]{64}', expected), 'Missing or invalid SHA-256.')
    require(hash_file(path) == expected, f'SHA-256 differs for {path.name}.')


def plain_member(root, name):
    require(type(name) is str and name and name not in ('.', '..') and not any(c in name for c in '/\\:'),
            'Expected a plain capture member filename.')
    path = root / name
    require(path.resolve(strict=True) == path and path.is_file(), 'Capture member must be a regular file in its folder.')
    return path


def packet_textures(path, version):
    """Walk the real Win64 v1/v2 binary shader bindings; the native replay verifies the remaining geometry/depth."""
    size = path.stat().st_size
    found = []
    with path.open('rb') as stream:
        def skip(n):
            require(0 <= n <= size-stream.tell(), 'Truncated binary packet member.')
            stream.seek(n, 1)
        def uint():
            return struct.unpack('<I',stream.read(4))[0]
        # Native D3D11 ABI for this packet family. packet_abi.cpp checks these sizes against the Windows SDK.
        skip(1176)
        skip(uint())  # input-layout blob
        for stage in ('vs','ps'):
            skip(uint())  # shader bytecode
            while (kind := uint()) != 0xffffffff:
                slot = uint()
                if kind == 0:
                    skip(uint())  # bound constant buffer
                elif kind == 3:
                    skip(52)  # D3D11_SAMPLER_DESC
                elif kind == 2:
                    view_format, dimension = struct.unpack('<II',stream.read(8)); skip(16)
                    w,h,mips,array,fmt,samples,quality,usage,bind,cpu,misc = struct.unpack('<11I',stream.read(44))
                    require(dimension == 4 and 0 < w <= 8192 and 0 < h <= 8192 and 0 < mips <= 15
                            and array == samples == 1 and not quality, 'Unsupported packet texture view or geometry.')
                    found.append(dict(stage=stage,slot=slot,width=w,height=h,mipLevels=mips,arraySize=array,
                                      format=fmt,viewFormat=view_format,sampleCount=samples))
                    compressed = 70 <= fmt <= 84 or 97 <= fmt <= 99
                    if compressed: unit = 8 if (70 <= fmt <= 72 or 79 <= fmt <= 81) else 16
                    elif 1 <= fmt <= 4: unit = 16
                    elif 5 <= fmt <= 8: unit = 12
                    elif 9 <= fmt <= 18: unit = 8
                    elif 23 <= fmt <= 47 or fmt in (87,90,91): unit = 4
                    elif 48 <= fmt <= 59: unit = 2
                    elif 60 <= fmt <= 65: unit = 1
                    else: raise ValueError('Unsupported texture format in packet inventory.')
                    for mip in range(mips):
                        mw,mh = max(1,w>>mip),max(1,h>>mip)
                        pitch = ((mw+3)//4 if compressed else mw)*unit
                        length = pitch*((mh+3)//4 if compressed else mh)
                        if version == 2 and fmt == 44 and pitch >= 128:
                            stored = uint(); require(0 < stored <= length,'Malformed packed texture length.'); length = stored
                        skip(length)
                else:
                    raise ValueError('Unsupported binary shader binding.')
    return found


def source_manifest(report):
    raw = report.read_bytes()
    doc = json.loads(raw)
    pair = doc['drawPair']
    require(doc['api'] == 'D3D11' and doc['pixelCaptureMode'] == 'draw_pair_rt0' and pair.get('packetRequested') is True,
            'Capture lacks opt-in private-packet provenance.')
    ordinal = selected_ordinal(doc)
    require(type(ordinal) is int and ordinal > 0 and pair['status'] == 'captured' and pair['directDrawOrdinalCaptured'] == ordinal
            and all(pair[k] is True for k in ('ordinalObserved', 'selectionComplete', 'rt0MatchesEvent')),
            'Native RT0 selection is incomplete.')
    require(doc['drawIdentityVersion'] == 1 and doc['drawIdentityStatus'] == 'complete'
            and re.fullmatch('[0-9a-f]{32}', doc['drawIdentitySession']) and doc['present'] > 0
            and all(doc[k] == 0 for k in ('drawIdentityIncompleteRows', 'detailRowsDropped', 'indirectDrawsObserved',
                                          'deferredSubmissionsObserved', 'deferredDrawsObserved')),
            'Native frame coverage or session identity is incomplete.')
    rows = doc['events']
    require(len(rows) == doc['drawCount'] + doc['drawIndexedCount'] and len(rows) >= ordinal
            and all(r['sequence'] == r['drawOrdinal'] == i for i, r in enumerate(rows, 1)), 'Ordinal coverage differs.')
    rule = 'first_matching_session_draw_key' if pair.get('requestedKey') is not None else 'requested_direct_draw_ordinal'
    manifest = row_manifest(report, sha256(raw).hexdigest(), doc, ordinal, rule)
    if pair.get('requestedKey') is not None:
        manifest.update(drawKey=pair['requestedKey'], keyMatchCount=pair['keyMatchCount'])
    return manifest


def row_manifest(report, source_hash, doc, ordinal, capture_rule):
    """Bind one selected RT0 row to its real report, capture-time digests and packet."""
    row = doc['events'][ordinal-1]
    cap, identity = row['pixelCapture'], row['identity']
    packet = cap.get('drawPacket')
    require(isinstance(packet, dict), 'Selected draw has no native private-packet record.')
    require(packet['status'] == 'captured', f"Native private packet unavailable: {packet['status']}.")
    require(packet.get('inputPolicy') == POLICY and isinstance(packet.get('textureInputs'), list),
            'No producer evidence for immutability of reflected, bound texture inputs.')
    bound = set()
    for texture in packet['textureInputs']:
        key = texture['stage'], texture['slot']
        # D3D11_USAGE_IMMUTABLE is 1. CPU write/read, writable output binding and shared
        # resources are incompatible with this narrow capture policy.
        require(key[0] in ('vs', 'ps') and type(key[1]) is int and 0 <= key[1] < 128 and key not in bound,
                'Invalid or repeated texture stage/slot.')
        require(texture['usage'] == 1 and texture['cpuAccessFlags'] == 0 and texture['miscFlags'] == 0
                and texture['bindFlags'] & 8 and not texture['bindFlags'] & (0x20 | 0x40 | 0x80)
                and texture['width'] > 0 and texture['height'] > 0 and texture['mipLevels'] > 0
                and texture['arraySize'] == 1 and texture['sampleCount'] == 1,
                'Possibly mutable or scene-derived bound texture prevents a transfer claim.')
        if key[0] == 'ps':
            match = [s for s in identity['psSrvs'] if s['slot'] == key[1]]
            require(len(match) == 1 and all(match[0][k] == texture[k] for k in
                    ('width', 'height', 'mipLevels', 'arraySize', 'sampleCount', 'viewFormat'))
                    and match[0]['resourceFormat'] == texture['format'], 'Packet texture differs from draw identity.')
        bound.add(key)
    rt = [r for r in identity['renderTargets'] if r['slot'] == 0]
    require(identity['status'] == 'complete' and len(rt) == 1 and identity['vsId'] > 0 and identity['psId'] > 0
            and cap['status'] == 'captured' and cap['forwarded'] is True and cap['rtIndex'] == 0
            and cap['stage'] == 'draw_rt0_before_after' and cap['captureRule'] == capture_rule
            and cap['layout'] == 'rgba16f' and cap['srgb'] is False and cap['sampleCount'] == 1
            and cap['viewFormat'] == 10 and cap['resourceFormat'] in (9, 10), 'Unsupported RT0 observation.')
    for capture_key, rt_key in [('identityViewId','viewId'), ('identityResourceId','resourceId'),
                                ('targetWidth','width'), ('targetHeight','height'), ('mipSlice','firstMip'),
                                ('arraySlice','firstSlice'), ('viewFormat','viewFormat'), ('resourceFormat','resourceFormat'),
                                ('sampleCount','sampleCount')]:
        require(cap[capture_key] == rt[0][rt_key], 'RT0 identity and selected plane disagree.')
    require(min(cap['identityViewId'], cap['identityResourceId']) > 0, 'RT0 object identity unavailable.')
    crop = {k: cap[k] for k in ('targetWidth','targetHeight','x','y','width','height')}
    w, h = crop['width'], crop['height']
    require(all(type(v) is int for v in crop.values()) and 0 < w <= crop['targetWidth'] <= 8192
            and 0 < h <= crop['targetHeight'] <= 8192 and w*h <= 2560*1440 and cap['rowBytes'] == w*8
            and 0 <= crop['x'] <= crop['targetWidth']-w and 0 <= crop['y'] <= crop['targetHeight']-h,
            'Invalid crop or stride.')
    names = {'packet': packet['file'], 'before': cap['beforeFile'], 'after': cap['afterFile']}
    hashes = dict(packet=packet['sha256'], before=packet['beforeSha256'], after=packet['afterSha256'])
    for kind, name in names.items():
        suffix = 'packet' if kind == 'packet' else f'{kind}.rgba16f'
        require(name == f'{report.name}.draw-{ordinal}.{suffix}', 'Captured file belongs to another report or draw.')
        path = plain_member(report.parent, name)
        require(0 < path.stat().st_size <= MAX_PACKET if kind == 'packet' else path.stat().st_size == w*h*8,
                'Capture member length mismatch.')
        checked_file(path, hashes[kind])
    with (report.parent/names['packet']).open('rb') as f:
        magic, version, low, high, level, seq, tw, th, x, y, pw, ph = struct.unpack('<4sIIi8I', f.read(48))
    require(magic == b'TDP1' and version in (1, 2) and seq == ordinal
            and (tw, th, x, y, pw, ph) == tuple(crop.values()), 'Packet header differs from the selected native draw.')
    binary = packet_textures(report.parent/names['packet'],version)
    by_slot = {(t['stage'],t['slot']): t for t in packet['textureInputs']}
    require(len(binary) == len(bound) and {(t['stage'],t['slot']) for t in binary} == bound
            and all(all(by_slot[(t['stage'],t['slot'])][k] == v for k,v in t.items()) for t in binary),
            'Capture-time immutable texture inventory differs from serialized packet inputs.')
    blend_keys = dict(enabled='blendEnabled', src='srcBlend', dst='dstBlend', op='blendOp',
                      srcAlpha='srcAlphaBlend', dstAlpha='dstAlphaBlend', opAlpha='alphaBlendOp', writeMask='writeMask')
    return dict(report=report.name, reportSha256=source_hash, present=doc['present'],
                processId=doc['processId'], session=doc['drawIdentitySession'], ordinal=ordinal, crop=crop,
                blend={k:row[v] for k,v in blend_keys.items()}, nativeFiles=names, nativeSha256=hashes,
                immutableTextureInputs=packet['textureInputs'], capturedAdapterLuid=[high,low])


def challenge(shape, nonce, original):
    """Nonconstant keyed plate, fully interior, with RGB different from native at each component."""
    h, w = shape
    seed = bytes.fromhex(nonce)
    require(len(seed) == 32, 'Invalid challenge nonce.')
    raw = shake_256(b'private-frozen-control-v1\0' + seed).digest(h*w*3*2)
    codes = (np.frombuffer(raw, dtype='<u2').reshape(h,w,3) % 1023) + 1
    codes = np.where(codes / 1024 == original[..., :3], codes % 1023 + 1, codes)
    plate = np.ones((h, w, 4), dtype='<f2')
    plate[..., :3] = codes / 1024
    return plate


def measure(folder, source, native_root, nonce):
    require({p.name for p in folder.iterdir()} == CONTROL_FILES and all(p.is_file() and not p.is_symlink() for p in folder.iterdir()),
            'Replay must supply exactly the original, five native controls and separate challenge readbacks.')
    meta = json.loads((folder/'result.json').read_bytes())
    require(meta['sequence'] == source['ordinal'] and meta['blend'] == source['blend'] and meta['backgroundAlpha'] == 1
            and meta['capturedAdapterLuid'] == source['capturedAdapterLuid'] == meta['replayAdapterLuid']
            and meta['adapterSelection'] == 'captured_luid' and meta['terrainAlpha'] == 'preserved'
            and meta['controls'] == ['black','white','gray','green','pattern','terrain']
            and all(meta[k] == v for k,v in source['crop'].items()), 'Private replay identity, adapter, geometry or controls differ.')
    shape = (source['crop']['height'], source['crop']['width'], 4)
    original = np.fromfile(native_root/source['nativeFiles']['before'], dtype='<f2').reshape(shape)
    expected = challenge(shape[:2], nonce, original)
    require((folder/'terrain-before.rgba16f').read_bytes() == expected.tobytes(), 'Independent challenge differs from its generated seed.')
    details = check_controls(folder, native_root/source['nativeFiles']['before'], native_root/source['nativeFiles']['after'])
    details['requiredFixedAlphaControls'] = list(details['requiredFixedAlphaControls'])
    def read(name):
        return np.fromfile(folder/(name+'.rgba16f'), dtype='<f2').reshape(shape).astype(np.float64)
    black, white = read('black')[..., :3], read('white')[..., :3]
    mult = (white-black).astype(np.float32).astype(np.float64)
    observed = read('terrain')[..., :3]
    prediction = mult * expected[..., :3] + black
    errors = np.abs(prediction - observed)
    scaled = errors / np.maximum(1., np.abs(observed))
    support = np.any((black != 0) | (white != 1) | (observed != expected[..., :3]), axis=2)
    active = expected[..., :3][support]
    varied = len(active) >= 2 and np.any(np.ptp(active.astype(np.float32), axis=0) > 0)
    point_outliers = int(np.any(scaled > POINT_TOLERANCE, axis=2).sum())
    passed = (details['status'] == 'fixed_alpha_rgb_match' and details['originalEvidence'] == 'captured_after_matched'
              and varied and point_outliers == 0)
    return dict(status='verified_tested_frozen_rgb' if passed else 'not_verified', numericStatus=details['status'],
                original=details['originalEvidence'], fit='M=white-black; E=black; prediction=M*independentBackground+E',
                destinationAlpha=1, changedBackgroundPixelsOnSupport=int(support.sum()), texturedOnSupport=bool(varied),
                totalPixels=shape[0]*shape[1], maxNormalizedPointError=float(scaled.max()),
                maxAllowedNormalizedError=POINT_TOLERANCE, outlierPixels=point_outliers,
                maxAbsLinearRgbError=float(errors.max()), p95MaxChannelAbsRgbOnSupport=float(np.quantile(errors[support].max(axis=1), .95)) if support.any() else None,
                controls=details), mult.astype(np.float32), black.astype(np.float32)


def audit(report, bundle, anchor):
    report, bundle = report.resolve(strict=True), bundle.resolve(strict=True)
    receipt = plain_member(bundle, 'receipt.json')
    checked_file(receipt, anchor)
    proof = json.loads(receipt.read_bytes())
    source = source_manifest(report)
    require(proof['schema'] == SCHEMA and proof['source'] == source, 'Receipt differs from the original capture.')
    controls = bundle/'controls'
    require(controls.resolve(strict=True) == controls and controls.is_dir(), 'Missing original controls directory.')
    require(proof['controlsSha256'].keys() == CONTROL_FILES, 'Receipt member set is incomplete.')
    for name, expected in proof['controlsSha256'].items():
        checked_file(plain_member(controls,name), expected)
    result, m, e = measure(controls, source, report.parent, proof['challengeNonce'])
    require(proof['verification'] == result, 'Numerical verification differs from the anchored receipt.')
    if result['status'] == 'verified_tested_frozen_rgb':
        fit = plain_member(bundle, 'coefficients.npz')
        checked_file(fit, proof['coefficientsSha256'])
        with np.load(fit, allow_pickle=False) as coeffs:
            require(set(coeffs.files) == {'multiply', 'add', 'destination_alpha'}
                    and np.array_equal(coeffs['multiply'],m) and np.array_equal(coeffs['add'],e)
                    and coeffs['destination_alpha'].shape == () and coeffs['destination_alpha'].item() == 1,
                    'Saved coefficients differ from the measured calibration.')
        layers = {'01-multiply.exr': m, '02-add.exr': e}
        if 'exrSha256' in proof:
            require(set(proof['exrSha256']) == set(layers), 'Missing verified EXR digests.')
            for name, values in layers.items():
                path = plain_member(bundle, name)
                checked_file(path, proof['exrSha256'][name])
                with OpenEXR.File(str(path)) as image:
                    rgb = image.channels()['RGB'].pixels
                    require(rgb.dtype == np.float32 and np.array_equal(values, rgb), 'EXR differs from verified RGB coefficients.')
        else:
            require(not any((bundle/name).exists() for name in layers), 'Unbound EXR in older receipt.')
    else:
        require(proof['coefficientsSha256'] is None and not (bundle/'coefficients.npz').exists(), 'Rejected fit has coefficients.')
        require(not proof.get('exrSha256') and not any(bundle.glob('*.exr')), 'Rejected fit has EXR output.')
    return proof


def produce(report, replay, trusted_exe_hash, out):
    report, replay, out = report.resolve(strict=True), replay.resolve(strict=True), out.resolve()
    require(not out.exists(), 'Choose a new output directory.')
    source = source_manifest(report)
    out.parent.mkdir(parents=True, exist_ok=True)
    # Windows may refuse to start an executable under a deeply nested capture directory.
    # Re-audit a copy on the output volume and publish it with a single rename.
    with TemporaryDirectory() as tmp, TemporaryDirectory(dir=out.parent) as stage:
        scratch = Path(tmp)
        local_replay = scratch/'replay_draw_packet.exe'
        shutil.copyfile(replay,local_replay)
        checked_file(local_replay,trusted_exe_hash)
        for kind, name in source['nativeFiles'].items():
            shutil.copyfile(report.parent/name,scratch/name)
            checked_file(scratch/name,source['nativeSha256'][kind])
        bundle = scratch/'bundle'
        bundle.mkdir()
        controls = bundle/'controls'
        seed = os.urandom(32).hex()
        w,h = source['crop']['width'],source['crop']['height']
        files = source['nativeFiles']
        before = np.fromfile(scratch/files['before'], dtype='<f2').reshape(h,w,4)
        challenge((h,w),seed,before).tofile(scratch/'challenge.rgba16f')
        result = subprocess.run([str(local_replay), '--rgb-controls', *(str(scratch/files[k]) for k in ('packet','before','after')),
                                 str(controls), str(scratch/'challenge.rgba16f')], check=False, capture_output=True, timeout=180)
        require(result.returncode == 0, 'Private native replay failed: '+result.stderr.decode(errors='replace')[:1000])
        numerical,m,e = measure(controls, source, scratch, seed)
        coeff_hash = None
        exr_hashes = {}
        if numerical['status'] == 'verified_tested_frozen_rgb':
            coeff = bundle/'coefficients.npz'
            np.savez_compressed(coeff, multiply=m, add=e, destination_alpha=np.float32(1))
            coeff_hash = hash_file(coeff)
            for name, values in [('01-multiply.exr', m), ('02-add.exr', e)]:
                write_rgb(bundle/name, values)
                exr_hashes[name] = hash_file(bundle/name)
        proof = dict(schema=SCHEMA, source=source, trustedReplaySha256=trusted_exe_hash, challengeNonce=seed,
                     controlsSha256={n:hash_file(controls/n) for n in sorted(CONTROL_FILES)}, verification=numerical,
                     coefficientsSha256=coeff_hash, exrSha256=exr_hashes, scope='Same frozen draw and native depth/uniforms, fixed RT0 destination alpha=1, before later scene rendering. Captured immutable texture contents remain fixed. This check evaluates only the tested backgrounds.')
        (bundle/'receipt.json').write_text(json.dumps(proof,indent=2,allow_nan=False)+'\n', encoding='utf-8')
        anchor = hash_file(bundle/'receipt.json')
        publish = Path(stage)/'review'
        shutil.copytree(bundle, publish)
        audit(report,publish,anchor)
        require(not out.exists(), 'Output directory already exists.')
        publish.rename(out)
    return anchor, proof


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    subs = cli.add_subparsers(dest='action',required=True)
    gen = subs.add_parser('produce'); gen.add_argument('report',type=Path); gen.add_argument('-o',type=Path,required=True)
    gen.add_argument('--replay',type=Path,required=True); gen.add_argument('--trusted-replay-sha256',required=True)
    chk = subs.add_parser('audit'); chk.add_argument('report',type=Path); chk.add_argument('bundle',type=Path)
    chk.add_argument('--receipt-sha256',required=True,help='Expected hash retained from the trusted production run.')
    args = cli.parse_args()
    try:
        if args.action == 'produce':
            anchor, proof = produce(args.report,args.replay,args.trusted_replay_sha256,args.o)
        else:
            anchor = args.receipt_sha256; proof = audit(args.report,args.bundle,anchor)
    except (ValueError,TypeError,KeyError,OSError,struct.error,subprocess.SubprocessError) as error:
        cli.exit(1,f'Private transfer verification failed: {error}\n')
    print(json.dumps(dict(receiptSha256=anchor, status=proof['verification']['status']), indent=2))
    return 0 if proof['verification']['status'] == 'verified_tested_frozen_rgb' else 2


if __name__ == '__main__':
    raise SystemExit(main())
