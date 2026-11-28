"""Build a held, capture-timed EXR sequence from an unbroken native group clip."""
import argparse
from hashlib import sha256
import json
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory

import numpy as np
import OpenEXR
import group_review
from packet_texture_join import disk_path

HERE = Path(__file__).resolve().parent
LAYERS = {"multiply": "01-multiply.exr", "add": "02-add.exr"}
CROP = ("targetWidth", "targetHeight", "x", "y", "width", "height")
REPORT = re.compile(r"draws-([1-9][0-9]*)-([1-9][0-9]*)(?:-shot-([1-9][0-9]*))?\.json\Z")


def require(value, message):
    if not value:
        raise ValueError(message)


def canonical(value):
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=True).encode("ascii")


def digest(data):
    return sha256(data).hexdigest()


def read(path, limit):
    require(path.is_file() and path.stat().st_size <= limit, "文件缺失或超过大小限制：" + path.name)
    with path.open("rb") as stream:
        data = stream.read(limit + 1)
    require(len(data) <= limit, "文件在读取时超限。")
    return data


def unique(pairs):
    obj = {}
    for k, v in pairs:
        require(k not in obj, "JSON 字段重复。")
        obj[k] = v
    return obj


def member(root, name):
    require(type(name) is str and name not in (".", "..", "") and not any(c in name for c in "/\\:"),
            "采集文件名无效。")
    path = root / name
    require(path.is_file() and path.resolve() == path, "采集文件缺失或目录不匹配：" + name)
    return path


def integer(obj, name, low=1, high=(1<<63)-1):
    value = obj[name]
    require(type(value) is int and low <= value <= high, "整数范围不符：" + name)
    return value


def geometry_data(packet):
    """Hash native geometry, shader, state, and material. Permit changing PS constant values only."""
    require(len(packet) >= 1180, "绘制包过短。")
    magic, version = struct.unpack_from("<II", packet)
    require(magic == 0x31504454 and version in (1, 2), "未知绘制包版本。")
    data = bytearray(packet)
    data[20:24] = bytes(4)  # draw ordinal can move with unrelated draws before the group
    pos = 1176

    def take(length):
        nonlocal pos
        start = pos
        pos += length
        require(0 <= length and pos <= len(data), "绘制包的项目超出范围。")
        return start

    def uint():
        return struct.unpack_from("<I", data, take(4))[0]

    take(uint())  # input layout
    for stage in ("vs", "ps"):
        take(uint())  # executable shader
        while (kind := uint()) != 0xffffffff:
            uint()  # register
            if kind == 0:
                size = uint(); offset = take(size)
                if stage == "ps":
                    data[offset:offset+size] = bytes(size)
            elif kind == 3:
                take(52)
            elif kind == 2:
                view = take(24)
                require(struct.unpack_from("<I", data, view+4)[0] == 4, "只核对二维纹理视图。")
                data[view+16:view+24] = bytes(8)  # inactive tail of the Win64 TEXTURE2D SRV union
                meta = struct.unpack_from("<11I",data,take(44))
                w,h,mips,array,fmt,samples,quality = meta[:7]
                require(0<w<=8192 and 0<h<=8192 and 0<mips<=15 and array==samples==1 and not quality,
                        "纹理结构无法核对。")
                bc = 70<=fmt<=84 or 97<=fmt<=99
                unit = (8 if 70<=fmt<=72 or 79<=fmt<=81 else 16) if bc else next(
                    (n for a,b,n in ((1,4,16),(5,8,12),(9,18,8),(23,47,4),(48,59,2),(60,65,1),
                                      (87,87,4),(90,91,4)) if a<=fmt<=b), 0)
                require(unit, "纹理格式无法核对。")
                for mip in range(mips):
                    mw,mh = max(1,w>>mip),max(1,h>>mip)
                    pitch = ((mw+3)//4 if bc else mw)*unit
                    size = pitch*((mh+3)//4 if bc else mh)
                    if version==2 and fmt==44 and pitch>=128:
                        stored = uint(); require(0<stored<=size,"深度纹理长度无效。"); size = stored
                    take(size)
            else:
                raise ValueError("未知着色器绑定。")
    # Native group replay verifies this trailing vertex/index/depth payload before export.
    return digest(data)


def frame_signature(path, doc):
    group = doc["drawMulti"]
    require(group["status"]=="contiguous_evidence" and group["packetRequested"] is True and
            group["allPrivatePacketsCaptured"] is True, "同帧采集不完整。")
    result=[]
    for ordinal in group["selectedOrdinals"]:
        row=doc["events"][ordinal-1]; cap=row["pixelCapture"]; info=cap["drawPacket"]
        require(integer(cap,"rgbByteChangedPixels") <= cap["width"]*cap["height"], "选中绘制没有可核对的变化。")
        native = member(path.parent,info["file"])
        require(native.name==f"{path.name}.draw-{ordinal}.packet", "绘制包名称不对应原始报告。")
        payload = read(native,8*1024**2)
        require(digest(payload)==info["sha256"], "采集时的绘制包摘要不符。")
        result.append({"row": {k:row[k] for k in (
            "type","elementCount","instances","firstElement","baseVertex","firstInstance","multiDrawKey",
            "drawThreadId","identity","blendEnabled","srcBlend","dstBlend","blendOp","srcAlphaBlend",
            "dstAlphaBlend","alphaBlendOp","writeMask")}, "state":geometry_data(payload),
            "target":{k:cap[k] for k in CROP + ("resourceFormat","viewFormat","sampleCount","mipSlice",
                     "arraySlice","identityResourceId","identityViewId","targetResourceId","targetViewId")}})
    require(2<=len(result)<=4,"同帧绘制数量不符。")
    return digest(canonical([doc["drawIdentitySession"],doc["sampledPresentThreadId"],doc["width"],doc["height"],
                             group["requestedKeys"],result]))


def load_clip(path):
    raw=read(path,1024**2); clip=json.loads(raw,object_pairs_hook=unique)
    require(set(clip)=={"schema","status","timingMode","clipId","processId","firstPresent","endPresentExclusive",
                        "qpcFrequency","endQpc","frames"} and clip["schema"]=="same-present-clip-capture-v1" and
            clip["status"]=="complete" and clip["timingMode"]=="present_qpc","需要完整、逐次 Present 计时的原生索引。")
    token=clip["clipId"]
    require(type(token) is str and re.fullmatch("[0-9a-f]{32}",token) and path.name==f"clip-{token}.json",
            "采集索引名称或批次身份不符。")
    pid=integer(clip,"processId"); first=integer(clip,"firstPresent"); end=integer(clip,"endPresentExclusive")
    freq=integer(clip,"qpcFrequency",high=2**53-1); end_tick=integer(clip,"endQpc")
    seal=json.loads(read(member(path.parent,path.name+".closed"),4096),object_pairs_hook=unique)
    expected=dict(schema="same-present-clip-close-v1",clipId=token,processId=pid,endPresentExclusive=end,
                  qpcFrequency=freq,endQpc=end_tick,indexSha256=digest(raw))
    require(canonical(expected)==canonical(seal),"末次 Present 的完成记录与索引不符。")
    rows=clip["frames"]
    require(type(rows) is list and len(rows)==4 and end==first+len(rows),"连续四帧采集不完整。")
    hashes=set(); frames=[]; stamp=None; observed=None
    for i,row in enumerate(rows):
        require(set(row)=={"index","present","qpc","report","sha256"} and integer(row,"index",0)==i
                and integer(row,"present")==first+i,"帧序号不连续。")
        tick=integer(row,"qpc")
        require((not frames or frames[-1]["qpc"]<tick) and tick<end_tick, "Present 时间戳重复或逆序。")
        name=row["report"]; match=REPORT.fullmatch(name)
        require(match and int(match[1])==pid and (not frames or match[2]==stamp),"原始报告进程或采集会话不符。")
        stamp=match[2]
        source=member(path.parent,name); data=read(source,32*1024**2)
        hashed=digest(data)
        require(hashed==row["sha256"] and hashed not in hashes,"原始帧重复或与采集摘要不符。")
        hashes.add(hashed); doc=json.loads(data,object_pairs_hook=unique)
        require(doc["api"]=="D3D11" and doc["pixelCaptureMode"]=="draw_multi_key_rt0"
                and integer(doc,"present")==first+i and integer(doc,"processId")==pid
                and integer(doc,"armPresentThreadId")==integer(doc,"sampledPresentThreadId")
                and integer(doc,"sessionShot")==int(match[3] or 1),"帧的身份或线程不符。")
        current=doc["sequenceTiming"]
        require(current["clipId"]==token and current["active"] is True and integer(current,"index",0)==i
                and integer(current,"qpc")==tick and integer(current,"count")==len(rows)
                and integer(current,"qpcFrequency")==freq, "帧与连续采集计时不一致或效果未激活。")
        sig=frame_signature(source,doc)
        require(observed is None or observed==sig,"会话、目标、裁剪、绘制族、材质或几何发生变化。")
        if frames:
            require(doc["sessionShot"]==frames[-1]["shot"]+1,"采集报告次序不连续。")
        frames.append(dict(path=source,qpc=tick,sha256=hashed,shot=doc["sessionShot"],present=first+i,
                           session=doc["drawIdentitySession"],keys=doc["drawMulti"]["requestedKeys"]))
        observed=sig
    return clip,frames,digest(raw),observed


def timeline(ticks,end,freq,display=60):
    require(display==60,"此导入器使用 60 Hz 显示网格。原始帧率由 Present 计时决定。")
    delta=[v-ticks[0] for v in ticks+[end]]
    require(0<delta[-1]<=10800*freq, "时长超出可导入范围。")
    grid=[(d*display+freq-1)//freq for d in delta]
    require(all(b>a for a,b in zip(grid,grid[1:])),"某个真实状态无法在显示网格上出现。")
    return dict(displayFps=display,qpcFrequency=freq,originQpc=str(ticks[0]),endQpcExclusive=str(end),
                offsetsSeconds=[d/freq for d in delta[:-1]],durationSeconds=delta[-1]/freq,interpolation="hold")


def pixel_digest(filename,crop):
    with OpenEXR.File(str(filename)) as image:
        pixels=image.channels()["RGB"].pixels
        require(pixels.shape==(crop["height"],crop["width"],3) and pixels.dtype==np.float32
                and np.isfinite(pixels).all(),"EXR 图层尺寸或数值无效。")
        return digest(pixels.tobytes())


def export(index,output,tools_folder):
    index=index.resolve(strict=True); output=disk_path(output)
    require(not output.exists(),"输出目录已存在。")
    clip,frames,anchor,signature=load_clip(index)
    timings=timeline([r["qpc"] for r in frames],clip["endQpc"],clip["qpcFrequency"])
    tools_folder=tools_folder.resolve(strict=True)
    caps=json.loads(read(tools_folder/"draw-review-capabilities.json",64*1024))
    tool=member(tools_folder,"VfxDrawReview.exe"); replay=member(tools_folder,"replay_draw_packet.exe")
    require(caps["samePresentGroupSequenceV1"] is True and caps["samePresentGroupReviewV1"] is True
            and digest(read(tool,32*1024**2))==caps["exeSha256"] and
            digest(read(replay,32*1024**2))==caps["replayExeSha256"],"本地核对工具与发布摘要不符。")
    output.parent.mkdir(parents=True,exist_ok=True)
    # Keep native replay, OpenEXR and their scratch files off deep capture paths.
    # Only ordinary file copies and the final manifest publication use the output path.
    with TemporaryDirectory() as work:
        staged=Path(work)/"sequence"; staged.mkdir()
        for folder in (*LAYERS,"evidence"): (staged/folder).mkdir()
        ordered=[]; sound=set(); crop=None
        for i,frame in enumerate(frames,1):
            slot=f"{i:06}"; report=frame["path"]; folder=staged/"evidence"/slot
            detail=group_review.review(report,folder,replay,caps["replayExeSha256"])
            receipt=read(folder/"review.json",1024**2)
            receipt_sha=digest(receipt)
            require(json.loads(receipt)==detail and detail["status"]=="group_layers", detail.get("reason","该帧不受支持。"))
            audit=group_review.audit(report,folder,receipt_sha)
            require(audit==detail and detail["sourceSha256"]==frame["sha256"]
                    and detail["present"]==frame["present"] and detail["requestedKeys"]==frame["keys"],"逐帧复核不符。")
            this_crop={k:detail["crop"][k] for k in CROP}
            require(crop is None or crop==this_crop,"画面范围中途改变。"); crop=this_crop
            layer_hashes={}; value_hashes=[]
            for key,filename in LAYERS.items():
                data=read(folder/filename,16*1024**2); h=digest(data)
                require(h==detail["outputSha256"][filename],"图层摘要不符。")
                value_hashes.append(pixel_digest(folder/filename,crop))
                layer_hashes[key]=h
                (staged/key/(slot+".exr")).write_bytes(data)
            sound.add(tuple(value_hashes))
            ordered.append(dict(present=frame["present"],qpc=str(frame["qpc"]),sourceReport=report.name,
                                sourceSha256=frame["sha256"],reviewSha256=receipt_sha,layers=layer_hashes))
        require(len(sound)>1,"所有采样状态的图层像素相同，无法证明动画。")
        require(digest(read(index,1024**2))==anchor,"采集索引在导出期间被修改。")
        importer=read(HERE/"import_group_sequence.jsx",256*1024)
        require(digest(importer)==caps["groupSequenceImporterSha256"],"AE 导入脚本与版本记录不符。")
        cfg=dict(schema="same-present-group-sequence-v1",count=len(frames),crop=crop,timeline=timings,
                 paths={key:key+"/000001.exr" for key in LAYERS},clipId=clip["clipId"],sourceClipSha256=anchor,
                 drawIdentitySession=frames[0]["session"],requestedKeys=frames[0]["keys"],drawStateSha256=signature,
                 contentSha256=digest(canonical([anchor,[r["layers"] for r in ordered]])),frames=ordered,
                 importerSha256=digest(importer),evidenceScope="active_sampled_window",wholeChangedGameScene="unmeasured")
        (staged/"sequence.json").write_text(json.dumps(cfg,indent=2,ensure_ascii=False),encoding="utf-8")
        (staged/"import_group_sequence.jsx").write_bytes(importer)
        shutil.copyfile(index,staged/"evidence"/index.name)
        shutil.copyfile(index.parent/(index.name+".closed"),staged/"evidence"/(index.name+".closed"))
        # Some Windows filesystem filters hold open files in reviewed folders.
        # The published directory receives its importable manifest last.
        output.mkdir()
        try:
            for child in staged.iterdir():
                if child.is_dir():
                    shutil.copytree(child,output/child.name)
                elif child.name!="sequence.json":
                    shutil.copyfile(child,output/child.name)
            shutil.copyfile(staged/"sequence.json",output/".sequence.pending")
            (output/".sequence.pending").rename(output/"sequence.json")
        except BaseException:
            shutil.rmtree(output)
            raise
    return cfg


def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("clip",type=Path); p.add_argument("-o","--output",type=Path,required=True)
    frozen=getattr(sys,"frozen",False)
    if not frozen:
        p.add_argument("--draw-review-folder",type=Path,required=True)
    a=p.parse_args()
    try:
        folder=Path(sys.executable).parent if frozen else a.draw_review_folder
        cfg=export(a.clip,a.output,folder)
        print(json.dumps(dict(status="sequence_layers",count=cfg["count"],sourceClipSha256=cfg["sourceClipSha256"],
                              contentSha256=cfg["contentSha256"],sequenceSha256=digest(read(disk_path(a.output)/"sequence.json",1024**2)))))
    except (OSError,ValueError,TypeError,KeyError,IndexError,struct.error,subprocess.TimeoutExpired) as e:
        p.exit(1,f"{e}\n")
    return 0


if __name__=="__main__":
    raise SystemExit(main())
