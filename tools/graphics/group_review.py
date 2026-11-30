"""Review one native same-Present group. Inputs and preserved controls belong to the actual original report."""
import argparse
from hashlib import sha256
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

import verify_frozen_packet as private
from pack_rt0_exr import write_rgb

SCHEMA = 'same-present-group-review-v1'
RGB_LIMIT = 2 * float(np.finfo(np.float16).eps)
LAYERS = ('01-multiply.exr', '02-add.exr')
NATIVE_REASONS = {
    'intervening_direct_draw': '两笔目标之间插入了其他直接绘制。',
    'intervening_resource_command': '两笔目标之间记录到资源操作。',
    'match_budget_exceeded': '该帧匹配笔数超过采集上限。',
    'rt0_mismatch': '绘制使用的颜色目标、视图或采样区不同。',
    'private_packet_unavailable': '至少一笔缺少可验证的私有包。',
    'frame_coverage_incomplete': '帧内直接绘制记录不完整。',
    'requested_key_absent': '该帧没有出现全部请求的绘制标识。',
    'selected_pair_unavailable': '至少一笔未取得前后像素。',
    'rt0_plane_discontinuity': '相邻绘制的前后图像不相接。',
    'unsafe_pipeline_outputs': '绘制还涉及未获验证的其他输出。',
}


class Unsupported(ValueError):
    pass


def check(ok, reason):
    if not ok:
        raise Unsupported(reason)


def write_json(path, obj):
    path.write_text(json.dumps(obj, ensure_ascii=False, allow_nan=False, indent=2)+'\n', encoding='utf8')


def draw_key(row, session):
    """Same 64-bit session FNV and Win32 argument words used by observed_draw_key."""
    ident = row['identity']
    words = [int(row['type']=='draw_indexed'), row['elementCount'], row['instances'], row['psSlotsReflected']]
    if row['srcBlend']==2:
        words.append(0xadd00001)
    words.extend((row['srcAlphaBlend'],ident['vsId'],ident['psId']))
    for bindings in (ident['psSrvs'],ident['renderTargets']):
        words.append(len(bindings))
        for binding in bindings:
            words.extend(binding[k] for k in ('slot','viewId','resourceId'))
    words.extend(ident['colorWriteMasks'])
    depth=ident['depthStencil']
    words.extend(depth[k] for k in ('viewId','resourceId','bound','defaultState','depthTestEnabled','stencilTestEnabled',
                                    'depthWriteMask','stencilWriteMask','depthMayWrite','stencilMayWrite'))
    value = 14695981039346656037
    for byte in session.encode('ascii') + struct.pack('<'+'I'*len(words), *words):
        value = ((value ^ byte)*1099511628211) & 0xffffffffffffffff
    return f'{value or 1:016x}'


def select(doc, receipt):
    check(doc.get('api')=='D3D11' and doc.get('pixelCaptureMode')=='draw_multi_key_rt0',
          '请选择同一帧多笔绘制的原始 D3D11 报告。')
    group=doc['drawMulti']
    native=group['status']
    receipt['nativeStatus']=native
    raw_ord=group['selectedOrdinals']
    if isinstance(raw_ord,list) and len(raw_ord)<=4 and all(type(i) is int and i>0 for i in raw_ord):
        receipt['ordinals']=raw_ord
    if native!='contiguous_evidence':
        reasons=[r.get('pixelCapture',{}).get('drawPacket',{}).get('status') for r in doc['events']]
        receipt['nativePacketStatuses']=[s for s in reasons if s]
        reason=NATIVE_REASONS.get(native,'原生采集未确认选中绘制连续。')
        if 'mutable_or_scene_texture_input' in reasons:
            reason+=' 至少一笔读取可变纹理或场景纹理。'
        raise Unsupported(reason)
    keys=group['requestedKeys']
    check(group['version']==1 and group['scope']=='observed_commands_and_fp16_crop_only' and group['transferVerified'] is False
          and group['maxPairs']==4 and group['maxPacketBytesPerDraw']==8*1024**2, '同帧采集协议或预算不匹配。')
    check(isinstance(keys,list) and 2<=len(keys)<=3 and all(isinstance(k,str) and re.fullmatch('[0-9a-f]{16}',k) for k in keys)
          and len(set(keys))==len(keys), '请求的绘制标识不完整或重复。')
    session=doc['drawIdentitySession']
    rows=doc['events']
    check(doc['drawIdentityVersion']==1 and doc['drawIdentityStatus']=='complete' and re.fullmatch('[0-9a-f]{32}',session)
          and doc['processId']>0 and doc['sessionShot']>0 and doc['present']>0
          and all(doc[k]==0 for k in ('drawIdentityIncompleteRows','detailRowsDropped','indirectDrawsObserved','deferredSubmissionsObserved','deferredDrawsObserved'))
          and len(rows)==doc['drawCount']+doc['drawIndexedCount']<=8192
          and all(r['sequence']==r['drawOrdinal']==n for n,r in enumerate(rows,1)), '帧、进程、会话或直接绘制序号不完整。')
    matches=[r['sequence'] for r in rows if r.get('multiDrawKey') in keys]
    check(raw_ord==matches and 2<=len(matches)<=4 and group['matchCount']==len(matches)
          and set(rows[i-1]['multiDrawKey'] for i in matches)==set(keys)
          and matches==list(range(matches[0], matches[-1]+1)), '预期绘制和实际序号不一致、重复或不相邻。')
    check(all(group[k] is True for k in ('completeDirectCoverage','allKeysObserved','adjacentDirectOrdinals','sameRt0AndCrop','afterBeforeHashChain'))
          and group['observedCommandBetweenMatches'] is False, '原生报告未确认目标一致或相邻绘制间没有资源操作。')
    check(group['packetRequested'] is True and group['allPrivatePacketsCaptured'] is True, '本次只保存了前后像素，缺少每笔的私有回放包。')
    check([r['sequence'] for r in rows if 'pixelCapture' in r]==matches, '报告包含额外或缺失的逐笔像素记录。')
    receipt.update(present=doc['present'], processId=doc['processId'], drawIdentitySession=session, requestedKeys=keys)
    return [rows[i-1] for i in matches]


def collect_sources(report, doc, selected, receipt):
    sources=[]
    rt0=None
    for row in selected:
        ident, cap = row['identity'], row['pixelCapture']
        blend=tuple(row[k] for k in ('srcBlend','dstBlend','srcAlphaBlend','dstAlphaBlend'))
        check(row['type'] in ('draw','draw_indexed') and row['instances']>0 and row['elementCount']>0
              and row['blendEnabled'] is True and row['blendOp']==row['alphaBlendOp']==1 and row['writeMask']==15
              and blend in ((5,6,1,6),(5,6,2,6),(2,2,1,2)), '绘制、颜色写入或混合规则超出可验证范围。')
        check(ident['status']=='complete' and ident['predicated'] is False and row['psSlotsReflected'] is True
              and len(ident['renderTargets'])==1 and len(ident['colorWriteMasks'])==8 and ident['colorWriteMasks'][0]==15
              and draw_key(row,doc['drawIdentitySession'])==row['multiDrawKey'], '会话绘制标识与重新计算的管线身份不符。')
        state=cap['pipelineConstraints']
        check(state['context']=='immediate' and state['predicationBound'] is False and state['colorTargetCount']==1
              and state['colorTargetSlots']==[0] and state['inspectedOutputUavSlots']==64 and state['outputUavSlots']==[]
              and state['streamOutputSlots']==[] and all(state['depthStencil'][flag] is False and ident['depthStencil'][flag] is False
              for flag in ('depthMayWrite','stencilMayWrite')), '存在额外渲染目标、条件绘制、深度或模板写入。')
        check(cap['mipSlice']==cap['arraySlice']==0 and 0<cap['width']<=512 and 0<cap['height']<=512,'采样区或纹理子资源超出协议。')
        signature=tuple(cap[k] for k in ('identityResourceId','identityViewId','targetResourceId','targetViewId','viewFormat',
                        'resourceFormat','mipSlice','arraySlice','targetWidth','targetHeight','x','y','width','height','sampleCount'))
        check(rt0 is None or rt0==signature,'各笔的颜色目标、视图、格式或裁剪不一致。')
        rt0=signature
        packet=cap['drawPacket']
        check(packet['status']=='captured' and cap['beforeSha256']==packet['beforeSha256'] and cap['afterSha256']==packet['afterSha256'],
              '原始前后像素的摘要与该笔私有包不相符。')
        check(not sources or sources[-1]['nativeSha256']['after']==cap['beforeSha256'],'实测前后像素在相邻两笔间不相接。')
        ordinal=row['sequence']
        name=f'{report.name}.draw-{ordinal}.packet'
        check(packet['file']==name and (report.parent/name).stat().st_size<=8*1024**2,'私有包的文件名或大小不匹配。')
        src=private.row_manifest(report, receipt['sourceSha256'], doc, ordinal, 'bounded_matching_session_keys')
        with (report.parent/name).open('rb') as stream:
            stream.seek(48)
            arguments=struct.unpack('<4IiI',stream.read(24))
        expected=(int(row['type']=='draw_indexed'),row['elementCount'],row['instances'],
                  row['firstElement'],row['baseVertex'],row['firstInstance'])
        check(arguments==expected,'绘制包中的几何参数与原始报告不符。')
        src['multiDrawKey']=row['multiDrawKey']
        sources.append(src)
    receipt['crop']=sources[0]['crop']
    return sources


def control(source, real_root, scratch, tool, proof_root):
    names=source['nativeFiles']
    for kind,name in names.items():
        shutil.copyfile(real_root/name,scratch/name)
        private.checked_file(scratch/name,source['nativeSha256'][kind])
    crop=source['crop']; shape=(crop['height'],crop['width'],4)
    before=np.fromfile(scratch/names['before'], dtype='<f2').reshape(shape)
    nonce=os.urandom(32).hex()
    private.challenge(shape[:2],nonce,before).tofile(scratch/'challenge.rgba16f')
    plates=scratch/'controls'
    run=subprocess.run([str(tool),'--rgb-controls',*(str(scratch/names[k]) for k in ('packet','before','after')),
                        str(plates),str(scratch/'challenge.rgba16f')],capture_output=True,timeout=180)
    check(run.returncode==0, '私有回放未能生成该笔的原底与换底对照。')
    measurement,m,e=private.measure(plates,source,scratch,nonce)
    hashes={name:private.hash_file(plates/name) for name in sorted(private.CONTROL_FILES)}
    check(hashes['original.rgba16f']==source['nativeSha256']['after'],'该笔私有原底回放与 GPU 实测 RGBA 前后像不符。')
    proof_root.mkdir()
    shutil.copytree(plates,proof_root/'controls')
    for name,expected in hashes.items():
        private.checked_file(proof_root/'controls'/name,expected)
    proof=dict(schema='same-present-draw-controls-v1', source=source, challengeNonce=nonce, controlsSha256=hashes, verification=measurement)
    write_json(proof_root/'proof.json',proof)
    return m,e,dict(ordinal=source['ordinal'], folder=proof_root.name, proofSha256=private.hash_file(proof_root/'proof.json'),
                    originalSha256=hashes['original.rgba16f'], status=measurement['status'],
                    maxNormalizedPointError=measurement['maxNormalizedPointError'])


def append_draw(gains,emissions,m,e):
    if gains is None:
        return m.astype(np.float64),e.astype(np.float64)
    gains*=m
    emissions*=m
    emissions+=e
    return gains,emissions


def original_group(report,sources,gains,emissions):
    crop=sources[0]['crop']
    shape=(crop['height'],crop['width'],4)
    def pixels(which,key):
        return np.fromfile(report.parent/sources[which]['nativeFiles'][key],dtype='<f2').reshape(shape)[...,:3].astype('float64')
    before,after=pixels(0,'before'),pixels(-1,'after')
    actual=before*gains+emissions
    scaled=np.max(np.abs(actual-after)/np.maximum(1,np.abs(after)),axis=2)
    check(np.isfinite(scaled).all(),'合并图层出现无法核对的像素。')
    return dict(status='exact_sequential_rgba16f', originalVerifiedDraws=len(sources),
                totalPixels=scaled.size, maxNormalizedRgbError=float(scaled.max()), maxAllowedNormalizedError=RGB_LIMIT,
                foldedRgbFp16ExactPixels=int(np.all(actual.astype('<f2')==after,axis=2).sum()),
                outlierPixels=int(np.count_nonzero(scaled>RGB_LIMIT)))


def evaluate(report, doc, receipt, staged, replay, trusted_hash):
    selected=select(doc,receipt)
    sources=collect_sources(report,doc,selected,receipt)
    check(replay is not None and trusted_hash is not None,'缺少受信任的本地回放工具或发布摘要。')
    receipt['trustedReplaySha256']=trusted_hash
    gains=emissions=None
    evidence=receipt['perDrawControls']
    with TemporaryDirectory() as tmp:
        work=Path(tmp)
        tool=work/'replay_draw_packet.exe'
        shutil.copyfile(replay,tool)
        private.checked_file(tool,trusted_hash)
        for source in sources:
            with TemporaryDirectory(dir=work) as step:
                m,e,details=control(source,report.parent,Path(step),tool,staged/f"draw-{source['ordinal']}")
            evidence['draws'].append(details)
            check(details['status']=='verified_tested_frozen_rgb','至少一笔未通过独立纹理背景的私有对照。')
            evidence['verifiedCount']+=1
            gains,emissions=append_draw(gains,emissions,m,e)
    evidence['status']='verified_tested_draws'
    # Include the real user-facing FP32 rounding when checking the final pair.
    gains,emissions=gains.astype(np.float32),emissions.astype(np.float32)
    receipt['original']=original_group(report,sources,gains,emissions)
    for source in sources:
        for kind,name in source['nativeFiles'].items():
            private.checked_file(report.parent/name,source['nativeSha256'][kind])
    check(receipt['original']['outlierPixels']==0,'逐笔回放已核对，合并图层在原底上的像素偏差超过上限。')
    for name,values in zip(LAYERS,(gains,emissions)):
        write_rgb(staged/name,values)
    receipt.update(status='group_layers', reason='同一帧的连续绘制已逐笔通过原底和独立纹理底核对。合并图层通过原底误差检查。',
                   outputSha256={name:private.hash_file(staged/name) for name in LAYERS})


def review(report, output, replay=None, trusted_hash=None):
    report=Path(report).resolve(strict=True)
    output=Path(output).resolve()
    if output.exists():
        raise FileExistsError('请选择新的结果目录。')
    if report.stat().st_size>32*1024**2:
        raise ValueError('原报告超过 32 MiB。')
    raw=report.read_bytes(); doc=json.loads(raw)
    if not isinstance(doc,dict) or not isinstance(doc.get('events'),list):
        raise ValueError('原始绘制 JSON 格式无效。')
    result=dict(schema=SCHEMA,sourceSha256=sha256(raw).hexdigest(),status='unsupported',reason='',ordinals=[],
                original=dict(status='not_verified'),perDrawControls=dict(status='not_verified',verifiedCount=0,draws=[]),
                wholeGroupHeldOut=dict(status='not_measured',reason='本次记录未包含整组在另一背景上独立渲染的实机样本。'),
                outputSha256={},scope='本次 Present 的局部 FP16 颜色目标、固定的采样资源及受监测命令。')
    output.parent.mkdir(parents=True,exist_ok=True)
    with TemporaryDirectory(dir=output.parent) as stage:
        product=Path(stage)/'group';product.mkdir()
        try:
            evaluate(report,doc,result,product,replay,trusted_hash)
            private.checked_file(report,result['sourceSha256'])
        except Unsupported as ex:
            result.update(status='unsupported',reason=str(ex))
        except (KeyError,IndexError,TypeError,ValueError,struct.error,FileNotFoundError,subprocess.TimeoutExpired) as ex:
            result.update(status='unsupported',reason='原始绘制、私有包或回放对照未通过核对。', detail=str(ex)[:400])
        if result['status']!='group_layers':
            result['outputSha256']={}
            for name in LAYERS:
                (product/name).unlink(missing_ok=True)
        write_json(product/'review.json',result)
        if output.exists():
            raise FileExistsError('结果目录已存在。')
        product.rename(output)
    return result


def audit(report, folder, anchor):
    """Re-measure saved native controls and the exported EXRs under a separately retained receipt hash."""
    report=Path(report).resolve(strict=True);folder=Path(folder).resolve(strict=True)
    path=private.plain_member(folder,'review.json')
    private.checked_file(path,anchor)
    result=json.loads(path.read_bytes())
    check(result['schema']==SCHEMA and result['status']=='group_layers'
          and result['wholeGroupHeldOut']['status']=='not_measured','此回执没有可复核的组图层。')
    private.checked_file(report,result['sourceSha256'])
    doc=json.loads(report.read_bytes())
    observed={'sourceSha256':result['sourceSha256']}
    selected=select(doc,observed);sources=collect_sources(report,doc,selected,observed)
    check(all(result[k]==v for k,v in observed.items()),'组回执与当前原始报告不一致。')
    records=result['perDrawControls']
    check(records['status']=='verified_tested_draws' and records['verifiedCount']==len(records['draws'])==len(sources),
          '逐笔对照的数量或状态不符。')
    gains=emissions=None
    for src,row in zip(sources,records['draws']):
        check(row['ordinal']==src['ordinal'] and row['folder']==f"draw-{src['ordinal']}",'保留的逐笔对照序号不符。')
        base=folder/row['folder']
        check(base.resolve(strict=True)==base and (base/'controls').resolve(strict=True)==base/'controls','对照目录发生改变。')
        path=private.plain_member(base,'proof.json')
        private.checked_file(path,row['proofSha256'])
        proof=json.loads(path.read_bytes())
        check(proof['schema']=='same-present-draw-controls-v1' and proof['source']==src
              and set(proof['controlsSha256'])==private.CONTROL_FILES,'保留对照与当前绘制来源不符。')
        for name,digest in proof['controlsSha256'].items():
            private.checked_file(private.plain_member(base/'controls',name),digest)
        measure,m,e=private.measure(base/'controls',src,report.parent,proof['challengeNonce'])
        check(measure==proof['verification'] and measure['status']==row['status']=='verified_tested_frozen_rgb'
              and measure['maxNormalizedPointError']==row['maxNormalizedPointError']
              and proof['controlsSha256']['original.rgba16f']==row['originalSha256']==src['nativeSha256']['after'],
              '重新计算的原底或换底像素与回执不一致。')
        gains,emissions=append_draw(gains,emissions,m,e)
    gains,emissions=gains.astype(np.float32),emissions.astype(np.float32)
    check(result['original']==original_group(report,sources,gains,emissions) and result['original']['outlierPixels']==0
          and set(result['outputSha256'])==set(LAYERS),'保存的合成检查与重新计算不符。')
    for name,values in zip(LAYERS,(gains,emissions)):
        path=private.plain_member(folder,name);private.checked_file(path,result['outputSha256'][name])
        with OpenEXR.File(str(path)) as image:
            pixels=image.channels()['RGB'].pixels
            check(pixels.dtype==np.float32 and np.array_equal(pixels,values),'发布 EXR 与逐笔合成的浮点数值不符。')
    return result


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('report',type=Path)
    mode=parser.add_mutually_exclusive_group(required=True)
    mode.add_argument('-o','--output',type=Path)
    mode.add_argument('--audit',type=Path)
    parser.add_argument('--receipt-sha256')
    parser.add_argument('--replay',type=Path);parser.add_argument('--trusted-replay-sha256')
    args=parser.parse_args()
    try:
        if args.audit is None:
            result=review(args.report,args.output,args.replay,args.trusted_replay_sha256)
            digest=private.hash_file(args.output/'review.json')
        else:
            result=audit(args.report,args.audit,args.receipt_sha256)
            digest=args.receipt_sha256
    except (ValueError,OSError,TypeError,KeyError,IndexError,struct.error) as error:
        parser.exit(1,f'组检查失败。{error}\n')
    print(json.dumps(dict(status=result['status'],sourceSha256=result['sourceSha256'],reviewSha256=digest),ensure_ascii=True))
    return 0


if __name__=='__main__':
    raise SystemExit(main())
