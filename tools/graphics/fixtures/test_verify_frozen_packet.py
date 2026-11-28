import json
import os
from pathlib import Path
import shutil
import struct
from tempfile import TemporaryDirectory
import unittest

import numpy as np

from draw_pair_selection import selected_ordinal
from verify_frozen_packet import audit, challenge, hash_file, measure, source_manifest


class FrozenEvidence(unittest.TestCase):
    def setUp(self):
        self.temp = TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.controls = self.root/'controls'; self.controls.mkdir()
        x, y = np.meshgrid(np.arange(16), np.arange(9))
        self.original = np.stack((x/16, y/16, (x+y)/32, np.ones_like(x)), axis=2).astype('<f2')
        self.nonce = '42'*32
        self.meta = dict(status='baseline_exact',method='isolated_packet_rgb_controls_v1',stage='single_draw_rt0_linear',
                         sequence=2,x=0,y=0,width=16,height=9,targetWidth=16,targetHeight=9,nativeAfterComparedBytes=16*9*8,
                         controls=['black','white','gray','green','pattern','terrain'],backgroundAlpha=1, blend={'op':1},
                         capturedAdapterLuid=[0,3],replayAdapterLuid=[0,3],adapterSelection='captured_luid',terrainAlpha='preserved')
        self.source = dict(ordinal=2,blend={'op':1},capturedAdapterLuid=[0,3],nativeFiles={'before':'b','after':'a'},
                           crop={k:self.meta[k] for k in ['targetWidth','targetHeight','width','height','x','y']})

    def renders(self, effect):
        def save(name, image):
            image.astype('<f2').tofile(self.controls/(name+'.rgba16f'))
        (self.controls/'result.json').write_text(json.dumps(self.meta),encoding='utf-8')
        self.original.tofile(self.root/'b'); effect(self.original).astype('<f2').tofile(self.root/'a')
        save('original',effect(self.original))
        for n,seed in [('black',[0,0,0,1]),('white',[1,1,1,1]),('gray',[.5,.5,.5,1]),('green',[0,1,0,1])]:
            save(n,effect(np.broadcast_to(seed,self.original.shape)))
        for n,key in [('pattern','31'*32),('terrain',self.nonce)]:
            bg = challenge(self.original.shape[:2],key,self.original)
            save(n+'-before',bg); save(n,effect(bg))

    def test_per_channel_signed_hdr_transfer_passes_independent_texture(self):
        self.renders(lambda b: b*np.array([.25,-.5,2.,1.]) + [-.125,.5,2.,0.])
        result,m,e = measure(self.controls,self.source,self.root,self.nonce)
        self.assertEqual(result['status'],'verified_tested_frozen_rgb')
        self.assertEqual(result['changedBackgroundPixelsOnSupport'],144)
        np.testing.assert_array_equal(m[0,0],[.25,-.5,2.]); np.testing.assert_array_equal(e[0,0],[-.125,.5,2.])

    def test_displaced_scene_color_counterexample_on_regenerated_backgrounds(self):
        self.renders(lambda b: np.roll(b,1,axis=1))
        result,_,_ = measure(self.controls,self.source,self.root,self.nonce)
        self.assertEqual(result['status'],'not_verified')
        self.assertEqual(result['numericStatus'],'outside_rgb_tolerance')
        self.assertGreater(result['outlierPixels'],100)

    def test_reused_challenge_or_wrong_native_after_cannot_pass(self):
        self.renders(lambda b:b*.5)
        with self.assertRaisesRegex(ValueError,'challenge differs'):
            measure(self.controls,self.source,self.root,'77'*32)
        (self.root/'a').write_bytes((self.root/'b').read_bytes())
        with self.assertRaisesRegex(ValueError,'captured after'):
            measure(self.controls,self.source,self.root,self.nonce)

    def test_empty_effect_support_does_not_qualify(self):
        self.renders(lambda b:b)
        result,_,_ = measure(self.controls,self.source,self.root,self.nonce)
        self.assertEqual(result['status'],'not_verified'); self.assertEqual(result['changedBackgroundPixelsOnSupport'],0)


# Optional point tests use a source-over positive with an immutable texture at draw 2,
# its private replay receipt, and a negative capture with a mutable shader input.
def fixture_path(key):
    value = os.environ.get(key)
    return Path(value).resolve() if value else None


REPORT = fixture_path('VFXRECORDER_TEST_FROZEN_REPORT')
NEGATIVE = fixture_path('VFXRECORDER_TEST_MUTABLE_REPORT')
BUNDLE = fixture_path('VFXRECORDER_TEST_FROZEN_BUNDLE')


@unittest.skipUnless(REPORT and NEGATIVE and BUNDLE, 'optional captured-draw fixtures were not supplied')
class Integrity(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory(); self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        for p in REPORT.parent.glob(REPORT.name+'*'):
            shutil.copyfile(p,self.root/p.name)
        self.report = self.root/REPORT.name
        self.bundle = self.root/'bundle'; shutil.copytree(BUNDLE,self.bundle)
        self.anchor = hash_file(BUNDLE/'receipt.json')

    def test_native_reaudit_and_missing_or_falsified_texture_inventory(self):
        proof = audit(self.report,self.bundle,self.anchor)
        self.assertEqual(proof['verification']['status'],'verified_tested_frozen_rgb')
        doc = json.loads(self.report.read_bytes()); pkt=doc['events'][1]['pixelCapture']['drawPacket']
        pkt['textureInputs']=[]
        self.report.write_text(json.dumps(doc),encoding='utf-8')
        with self.assertRaisesRegex(ValueError,'serialized packet inputs'): source_manifest(self.report)
        del pkt['inputPolicy']
        self.report.write_text(json.dumps(doc),encoding='utf-8')
        with self.assertRaisesRegex(ValueError,'producer evidence'): source_manifest(self.report)

    def test_modified_plate_cannot_pass_audit_even_after_rehashing_receipt(self):
        plate = self.bundle/'controls'/'gray.rgba16f'
        data = bytearray(plate.read_bytes()); data[0]^=1;plate.write_bytes(data)
        with self.assertRaisesRegex(ValueError,'SHA-256 differs for gray'): audit(self.report,self.bundle,self.anchor)
        receipt = self.bundle/'receipt.json'; doc=json.loads(receipt.read_bytes())
        doc['controlsSha256'][plate.name]=hash_file(plate); receipt.write_text(json.dumps(doc),encoding='utf-8')
        with self.assertRaisesRegex(ValueError,'SHA-256 differs for receipt'): audit(self.report,self.bundle,self.anchor)

    def test_tampered_packet_native_plane_or_refraction_is_rejected(self):
        cap = json.loads(self.report.read_bytes())['events'][1]['pixelCapture']
        for f in (self.root/cap['drawPacket']['file'], self.root/cap['beforeFile']):
            raw=f.read_bytes(); bad=bytearray(raw); bad[-1]^=1; f.write_bytes(bad)
            with self.assertRaisesRegex(ValueError,'SHA-256 differs'): source_manifest(self.report)
            f.write_bytes(raw)
        with self.assertRaisesRegex(ValueError,'mutable_or_scene_texture_input'): source_manifest(NEGATIVE)

    def test_keyed_provenance_requires_first_eligible_row_and_complete_match_count(self):
        doc = json.loads(self.report.read_bytes()); key='a1'*8
        pair=doc['drawPair']; pair.update(requestedKey=key,requestedOrdinal=None,matchedOrdinal=2,keyMatchCount=1)
        doc['events'][1]['drawKey']=key
        doc['events'][1]['pixelCapture']['captureRule']='first_matching_session_draw_key'
        self.report.write_text(json.dumps(doc),encoding='utf-8')
        self.assertEqual(source_manifest(self.report)['drawKey'],key)
        from draw_pair_transfer import review_draw
        self.assertEqual(review_draw(self.report,self.root/'keyed')['drawOrdinal'],2)
        doc['events'][0]['drawKey']=key
        with self.assertRaisesRegex(ValueError,'match count'): selected_ordinal(doc)
        pair['keyMatchCount']=2
        with self.assertRaisesRegex(ValueError,'first eligible'): selected_ordinal(doc)


if __name__ == '__main__': unittest.main()
