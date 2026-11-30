"""Exercise transfer recovery through its native report, raw-plane and EXR entry points."""

from hashlib import sha256
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import numpy as np
import OpenEXR

from draw_pair_transfer import review_draw


class TestDrawPairTransfer(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.folder = Path(temp.name)
        y, x = np.indices((3, 8))
        self.a = np.stack((x / 8, y / 8, (x + y) / 8, np.full(x.shape, .5)), axis=2)
        self.b = np.stack(((1 + (3 * x + 2 * y) % 11) / 8, (3 + x) / 8, (8 - x) / 8, np.full(x.shape, .5)), axis=2)
        self.t = ((x % 3 + 1) / 4)[..., None]

    def shade(self, image, one, refract=False):
        # Source color and coverage supplied independently of the inverse being tested.
        source = np.roll(image[..., :3], 1, axis=1) if refract else np.array([-.5, .25, 4.])
        coverage = 1 - self.t
        rgb = coverage * source + (1 - coverage) * image[..., :3]
        alpha = (coverage if one else 0) + (1 - coverage) * image[..., 3:]
        return np.concatenate((rgb, alpha), axis=2)

    def pair(self, name, before, after, one, present=11):
        report = self.folder / f'{name}.json'
        h, w = before.shape[:2]
        target = dict(slot=0, resourceId=8, viewId=9, resourceFormat=10, viewFormat=10,
                      firstMip=0, firstSlice=0, width=w, height=h, sampleCount=1)
        cap = dict(status='captured', stage='draw_rt0_before_after', captureRule='requested_direct_draw_ordinal',
                   forwarded=True, rtIndex=0, layout='rgba16f', srgb=False, resourceFormat=10, viewFormat=10,
                   sampleCount=1, mipSlice=0, arraySlice=0, identityResourceId=8, identityViewId=9,
                   targetWidth=w, targetHeight=h, x=0, y=0, width=w, height=h, rowBytes=8*w)
        for side, frame in [('before', before), ('after', after)]:
            path = self.folder / f'{report.name}.draw-1.{side}.rgba16f'
            frame.astype('<f2').tofile(path)
            cap[f'{side}File'] = path.name
        identity = dict(status='complete', vsId=4, psId=5, predicated=False, psSrvs=[],
                        renderTargets=[target], colorWriteMasks=[15]*8, depthStencil={'bound': False})
        event = dict(type='draw', sequence=1, drawOrdinal=1, elementCount=3, firstElement=0, instances=1,
                     firstInstance=0, baseVertex=0, boundPsViews=0, identity=identity, pixelCapture=cap,
                     blendEnabled=True, srcBlend=5, dstBlend=6, blendOp=1, srcAlphaBlend=2 if one else 1,
                     dstAlphaBlend=6, alphaBlendOp=1, writeMask=15)
        doc = dict(api='D3D11', hostExecutable='private-fixture.exe', processId=7, present=present,
                   pixelCaptureMode='draw_pair_rt0', drawIdentityVersion=1, drawIdentityStatus='complete',
                   drawIdentitySession='0'*32, drawCount=1, drawIndexedCount=0, detailRowsDropped=0,
                   deferredDrawsObserved=0, drawIdentityIncompleteRows=0, indirectDrawsObserved=0,
                   deferredSubmissionsObserved=0, events=[event], drawPair=dict(requestedOrdinal=1,
                   directDrawOrdinalCaptured=1, status='captured', ordinalObserved=True, selectionComplete=True,
                   rt0MatchesEvent=True))
        report.write_text(json.dumps(doc), encoding='utf-8')
        return report

    def test_both_alpha_equations_preserve_signed_hdr_and_match_changed_texture(self):
        for one in (False, True):
            with self.subTest(alpha_src_one=one):
                primary = self.pair('primary', self.a, self.shade(self.a, one), one)
                held = self.pair('held', self.b, self.shade(self.b, one), one, 12)
                out = self.folder / f'review-{one}'
                result = review_draw(primary, out, held, 'controlled-fixture')
                self.assertEqual(result['sourceSha256'], sha256(primary.read_bytes()).hexdigest())
                self.assertEqual(json.loads((out/'review.json').read_bytes()), result)
                self.assertEqual(result['status'], 'complete')
                self.assertEqual(result['sameBackground']['exactFp16RgbaPixels'], self.t.size)
                self.assertEqual(result['heldOut']['status'], 'matched_tested_background')
                self.assertEqual(result['heldOut']['maxRgbFp16Steps'], 0)
                self.assertEqual(result['heldOut']['maxAlphaFp16Steps'], 0)
                self.assertGreater(result['heldOut']['changedBackgroundPixelsOnValidSupport'], 0)
                for name, expected in [('01-multiply.exr', np.repeat(self.t, 3, axis=2)),
                                       ('02-add.exr', (1 - self.t) * [-.5, .25, 4.])]:
                    with OpenEXR.File(str(out/name)) as decoded:
                        np.testing.assert_array_equal(decoded.channels()['RGB'].pixels, expected)

    def test_singular_even_when_rgb_unchanged_and_ill_conditioned_one_alpha(self):
        b = self.a.copy()
        b[0, :3, 3] = [1, 1, 1 - 2**-11]
        a = self.shade(b, True)
        a[0, 0] = b[0, 0]
        result = review_draw(self.pair('smoke', b, a, True), self.folder/'out')
        self.assertEqual((result['status'], result['validPixels']), ('partial', self.t.size - 3))
        self.assertEqual(result['recovery']['singularWithUnchangedRgb'], 1)
        self.assertEqual(result['recovery']['singularWithChangedRgb'], 1)
        self.assertEqual(result['recovery']['illConditioned'], 1)
        self.assertEqual([f.name for f in (self.folder/'out').iterdir()], ['review.json'])

    def test_zero_alpha_equation_small_denominator_can_still_be_well_conditioned(self):
        b = self.a.copy()
        b[..., 3] = 2**-9
        b[0, :2, 3] = [0, 2**-24]
        result = review_draw(self.pair('crack', b, self.shade(b, False), False), self.folder/'out')
        self.assertEqual(result['recovery']['singularDenominator'], 1)
        self.assertEqual(result['recovery']['illConditioned'], 1)
        self.assertEqual(result['validPixels'], self.t.size - 2)

    def test_scene_refraction_passes_original_then_fails_changed_pattern_and_blocks_exrs(self):
        p = self.pair('p', self.a, self.shade(self.a, False, True), False)
        h = self.pair('h', self.b, self.shade(self.b, False, True), False, 12)
        result = review_draw(p, self.folder/'out', h, 'controlled-fixture')
        self.assertEqual((result['status'], result['validPixels']), ('unsupported', self.t.size))
        self.assertEqual(result['sameBackground']['exactFp16RgbaPixels'], self.t.size)
        self.assertEqual(result['heldOut']['status'], 'failed')
        self.assertGreater(result['heldOut']['outlierPixels'], 0)
        self.assertEqual(result['outputSha256'], {})
        self.assertFalse((self.folder/'out'/'01-multiply.exr').exists())
        unconfirmed = review_draw(p, self.folder/'separate-time', h)
        self.assertEqual(unconfirmed['heldOut']['status'], 'unconfirmed')

    def test_misdirected_control_does_not_validate_and_existing_results_are_protected(self):
        p = self.pair('p', self.a, self.shade(self.a, True), True)
        r = review_draw(p, self.folder/'out', p, 'controlled-fixture')
        self.assertEqual(r['heldOut']['status'], 'inconclusive')
        h = self.pair('h', self.b, self.shade(self.b, True), True, 13)
        doc = json.loads(h.read_bytes())
        doc['events'][0]['identity']['psId'] += 1
        h.write_text(json.dumps(doc), encoding='utf-8')
        r = review_draw(p, self.folder/'wrong', h, 'controlled-fixture')
        self.assertEqual(r['heldOut']['status'], 'inconclusive')
        with self.assertRaises(FileExistsError):
            review_draw(p, self.folder/'out')
        self.assertTrue((self.folder/'out'/'review.json').is_file())

    def test_frozen_prediction_can_fail_even_if_a_common_transfer_is_feasible(self):
        reference, held = self.a.copy(), self.b.copy()
        reference[..., :3] = 0
        reference[..., 3] = held[..., 3] = 31/32
        def black_over(before):
            after = before * .63
            after[..., 3] += .37
            return after
        p = self.pair('p', reference, black_over(reference), True)
        h = self.pair('h', held, black_over(held), True, 12)
        result = review_draw(p, self.folder/'out', h, 'controlled-fixture')
        self.assertEqual((result['status'], result['validPixels']), ('unsupported', self.t.size))
        check = result['heldOut']
        self.assertEqual(check['incompatibleCommonTransferPixels'], 0)
        self.assertGreater(check['fixedPredictionOutlierPixels'], 0)
        self.assertFalse(result['outputSha256'])

    def test_unsupported_blend_and_identity_and_malformed_sidecars_publish_no_exr(self):
        p = self.pair('p', self.a, self.shade(self.a, False), False)
        orig = p.read_bytes()
        for i, change in enumerate((lambda d: d['events'][0].update(srcBlend=2),
                                    lambda d: d['drawPair'].update(selectionComplete=False),
                                    lambda d: d['events'][0]['pixelCapture'].update(identityResourceId=17))):
            doc = json.loads(orig)
            change(doc)
            p.write_text(json.dumps(doc), encoding='utf-8')
            result = review_draw(p, self.folder / str(i))
            self.assertEqual((result['status'], result['validPixels'], result['totalPixels']), ('unsupported', 0, self.t.size))
        p.write_bytes(orig)
        (self.folder / json.loads(orig)['events'][0]['pixelCapture']['afterFile']).write_bytes(b'')
        with self.assertRaisesRegex(ValueError, 'Incomplete'):
            review_draw(p, self.folder/'malformed')
        self.assertFalse((self.folder/'malformed').exists())

    def test_exr_failure_cannot_publish_half_an_export(self):
        p = self.pair('p', self.a, self.shade(self.a, True), True)
        with patch('draw_pair_transfer.write_rgb', side_effect=OSError('disk write failed')):
            with self.assertRaisesRegex(OSError, 'disk'):
                review_draw(p, self.folder/'failed')
        self.assertFalse((self.folder/'failed').exists())


if __name__ == '__main__':
    unittest.main()
