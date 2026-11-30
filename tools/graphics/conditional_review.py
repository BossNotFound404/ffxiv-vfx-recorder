"""Verify an original FP16 rendering conditional on a native snapshot of the draw's inputs."""
import argparse
from hashlib import file_digest, sha256
import json
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
from tempfile import TemporaryDirectory

from draw_pair_selection import selected_ordinal
from packet_texture_join import Reader, disk_path, plane_size, read_limited

END=0xffffffff
CROP=("targetWidth","targetHeight","x","y","width","height")
SHAPE=("width","height","mipLevels","arraySize","sampleCount","sampleQuality")
ORIGINAL=(*SHAPE,"format","viewFormat","usage","bindFlags","cpuAccessFlags","miscFlags")
SCHEMA="conditional-frozen-original-review-v1"


def need(condition,message):
    if not condition: raise ValueError(message)


def digest(path):
    with path.open("rb") as f:return file_digest(f,"sha256").hexdigest()


def is_digest(text):
    return isinstance(text,str) and re.fullmatch("[0-9a-f]{64}",text) is not None


def parse_json(data):
    def fields(pairs):
        result={}
        for k,v in pairs:
            need(k not in result,"JSON 含重复字段。");result[k]=v
        return result
    return json.loads(data,object_pairs_hook=fields)


def packet_inventory(data,row,cap,stencil=False):
    rd=Reader(data);header=rd.take(1176)
    magic,ver,low,high,level,ordinal,*crop=struct.unpack_from("<4sIIi8I",header)
    need(magic==b"TDP1" and ver==1 and ordinal==row["drawOrdinal"] and crop==[cap[k] for k in CROP],
         "绘制包头与记录的序号、画幅或采样位置不符。")
    args=struct.unpack_from("<4IiI",header,48)
    need(args==(int(row["type"]=="draw_indexed"),row["elementCount"],row["instances"],row["firstElement"],
                row["baseVertex"],row["firstInstance"]),"绘制几何参数不符。")
    blend=struct.unpack_from("<9IB",header,132)
    need(blend[0]==row["blendEnabled"] and blend[1]==0 and blend[2:8]==tuple(row[k] for k in (
        "srcBlend","dstBlend","blendOp","srcAlphaBlend","dstAlphaBlend","alphaBlendOp")) and blend[9]==row["writeMask"],
        "混合状态与绘制记录不符。")
    ds=row["identity"]["depthStencil"]
    de,dm,_,se,_,sw=struct.unpack_from("<4IBB",header,472)
    need((de,dm,se,sw)==(ds["depthTestEnabled"],ds["depthWriteMask"],ds["stencilTestEnabled"],ds["stencilWriteMask"]),
         "深度或模板状态与包不符。")
    expanded=0
    buffer_bytes=0
    buffer_copies=0
    depth_tags=0
    def buffer():
        nonlocal buffer_bytes,buffer_copies
        size=rd.uint()
        need(size>0,"绘制包内缓冲区长度无效。")
        rd.take(size)
        buffer_bytes+=size
        buffer_copies+=1
    def texture(vformat):
        nonlocal expanded,depth_tags
        w,h,n,arr,fmt,samples,q,usage,bind,cpu,misc=struct.unpack("<11I",rd.take(44))
        need(0<w<=8192 and 0<h<=8192 and 0<n<=15 and arr==samples==1 and q==0 and
             (usage,bind,cpu,misc)==(3,0,0x20000,0),"不支持的冻结纹理描述。")
        size=0
        for i in range(n):
            pitch,rows=plane_size(fmt,max(1,w>>i),max(1,h>>i))
            if fmt==44 and pitch>=128:
                depth_tags+=4
            native=pitch*rows;size+=native;expanded+=native
            need(expanded<=48*1024**2,"冻结纹理与深度超过原生预算。")
            rd.take(native)
        return dict(width=w,height=h,mipLevels=n,arraySize=arr,format=fmt,sampleCount=samples,
                    sampleQuality=q,viewFormat=vformat,rawBytes=size)
    rd.skip_blob()
    textures={}
    for stage in ("vs","ps"):
        rd.skip_blob();seen=set()
        while (kind:=rd.uint())!=END:
            slot=rd.uint()
            need((kind,slot) not in seen,"绘制包含重复着色器绑定。");seen.add((kind,slot))
            if kind==0 and slot<14:buffer()
            elif kind==3 and slot<16:rd.take(52)
            elif kind==2 and slot<128:
                view,dimension,first,count,*_=struct.unpack("<6I",rd.take(24))
                need(dimension==4 and len(textures)<16,"纹理视图或冻结绑定数量不支持。")
                entry=texture(view)
                need(first<entry["mipLevels"] and (count==END or 0<count<=entry["mipLevels"]-first),"纹理视图 mip 范围错误。")
                textures[(stage,slot)]=dict(**entry,firstMip=first,viewMipCount=count)
            else:raise ValueError("不支持的绘制包绑定。")
    vertex=set()
    while (slot:=rd.uint())!=END:
        need(slot<32 and slot not in vertex,"顶点槽重复或超限。");vertex.add(slot)
        rd.take(8);buffer()
    if args[0]:rd.take(8);buffer()
    bound=rd.uint();need(bound in (0,1),"深度绑定标记无效。")
    depth=None
    if bound:
        view,dim,flags,mip,_,_=struct.unpack("<6I",rd.take(24))
        need(view==45 and dim==3 and mip==0 and flags==ds["viewFlags"],"深度视图描述不符。")
        stencil_faces=struct.unpack_from("<8I",header,492)
        stencil_ops=stencil_faces[:3]+stencil_faces[4:7]
        writes_stencil=bool(se and sw and not flags&2 and any(op!=1 for op in stencil_ops))
        need(not (de and dm and not flags&1) and writes_stencil is stencil,"深度或模板写入状态与请求不符。")
        depth=texture(view)
        need(depth["format"]==44 and depth["mipLevels"]==1,"不支持的深度快照。")
    need(rd.pos==len(data),"绘制包末尾存在无法归属的数据。")
    return dict(version=ver,adapterLuid=[high,low],featureLevel=level,textures=textures,depth=depth,rawBytes=expanded,
                minimumStagingBytes=expanded+buffer_bytes,inputCopies=buffer_copies+len(textures)+bound,depthTags=depth_tags)


def check_inventory(observed,pkt,row):
    inv=pkt["inventory"];items=inv["textures"];declared=pkt["textureInputs"]; parsed=observed["textures"]
    need(inv["status"]=="complete" and not inv.get("detail") and len(items)==len(declared)==len(parsed)<=16
         and inv["textureAndDepthBytesComplete"] is True and inv["scope"]=="reflected_bound_vs_ps_textures"
         and (inv["vsId"],inv["psId"])==(row["identity"]["vsId"],row["identity"]["psId"])
         and all(inv[k] is False for k in ("geometryShaderBound","hullShaderBound","domainShaderBound"))
         and inv["textureAndDepthBytes"]==observed["rawBytes"],"原生输入清单、实际纹理数量或字节预算不符。")
    slots={(t["stage"],t["slot"]):t for t in items}
    listed={(t["stage"],t["slot"]):t for t in declared}
    need(slots.keys()==listed.keys()==parsed.keys(),"用于验证的纹理 stage/slot 不匹配。")
    visible={s["slot"]:s for s in row["identity"]["psSrvs"]}
    for key,t in slots.items():
        typ,slot=key;p=parsed[key]
        need(type(slot) is int and typ in ("vs","ps") and t["viewId"]>0 and t["resourceId"]>0 and t["usage"] in (0,1)
             and t["bindFlags"]&8 and t["cpuAccessFlags"]==t["miscFlags"]==0,"纹理身份或访问模式不支持。")
        need(t["resourceDimension"]==3 and t["viewDimension"]==4 and t["firstMip"]==p["firstMip"]
             and t["viewMipLevels"]==p["viewMipCount"]
             and all(listed[key].get(k)==t[k] for k in ORIGINAL if k!="sampleQuality" or k in listed[key])
             and all(t[k]==p[k] for k in (*SHAPE,"viewFormat","rawBytes","format")),"纹理输入描述与快照不符。")
        if typ=="ps":
            s=visible.get(slot)
            need(s is not None and all(s[k]==t[k] for k in (*SHAPE,"viewFormat","resourceId","viewId"))
                 and s["resourceFormat"]==t["format"] and s["firstMip"]==p["firstMip"]
                 and (s["mipCount"]==p["viewMipCount"] or p["viewMipCount"]==END and s["mipCount"]==p["mipLevels"]-p["firstMip"]),
                 "像素着色器纹理与所选绘制身份不符。")
    depth=inv["depthStencil"];ident=row["identity"]["depthStencil"];p=observed["depth"]
    need(depth["inspected"] is True and depth["bound"] is ident["bound"] and depth["bound"] is (p is not None),"冻结深度绑定不符。")
    if p is not None:
        need(depth["resourceDimension"]==depth["viewDimension"]==3 and depth["firstMip"]==0 and depth["viewMipLevels"]==1
             and depth["usage"]==0 and depth["bindFlags"]&0x40 and depth["cpuAccessFlags"]==depth["miscFlags"]==0
             and depth["format"] in (44,45) and all(depth[k]==p[k] for k in (*SHAPE,"viewFormat","rawBytes"))
             and all(ident[k]==depth[k] for k in (*SHAPE,"viewFormat","resourceId","viewId"))
             and ident["resourceFormat"]==depth["format"],"冻结深度尺寸、格式或身份不符。")


def checked_source(report,stencil=False):
    raw=read_limited(report,32*1024**2)
    doc=parse_json(raw)
    need(isinstance(doc,dict),"请选择原生冻结输入诊断报告。")
    pair=doc.get("drawPair")
    need(isinstance(pair,dict) and doc.get("api")=="D3D11" and doc.get("pixelCaptureMode")=="draw_pair_rt0" and
         pair.get("conditionalPacketRequested") is True and pair.get("packetRequested") is not True
         and pair.get("stencilDiagnosticRequested",False) is stencil,
         "请选择原生冻结输入诊断报告。")
    need(pair.get("status")=="captured","本帧原生选择结果："+str(pair.get("status","missing"))+"。")
    session=doc["drawIdentitySession"];rows=doc["events"];key=pair.get("requestedKey")
    if key is None:
        ordinal=selected_ordinal(doc)
    else:
        from group_review import draw_key
        matches=[r["drawOrdinal"] for r in rows if r.get("multiDrawKey")==key]
        need(isinstance(key,str) and re.fullmatch("[0-9a-f]{16}",key) and pair["requestedOrdinal"] is None and
             type(pair["keyMatchCount"]) is int and 0<len(matches)==pair["keyMatchCount"] and matches[0]==pair["matchedOrdinal"],
             "条件诊断键与实际首笔匹配不符。")
        ordinal=matches[0]
        need(key==draw_key(rows[ordinal-1],session),"所选键与重新计算的绘制身份不符。")
    need(type(ordinal) is int and ordinal==pair["directDrawOrdinalCaptured"] and pair["status"]=="captured"
         and re.fullmatch("[0-9a-f]{32}",session) and doc["drawIdentityVersion"]==1 and doc["drawIdentityStatus"]=="complete"
         and doc["processId"]>0 and doc["present"]>0 and doc["armPresentThreadId"]==doc["sampledPresentThreadId"]>0
         and all(pair[k] is True for k in ("ordinalObserved","selectionComplete","rt0MatchesEvent"))
         and all(doc[k]==0 for k in ("drawIdentityIncompleteRows","indirectDrawsObserved","deferredSubmissionsObserved",
                                     "deferredDrawsObserved","detailRowsDropped"))
         and 1<=ordinal<=len(rows)==doc["drawCount"]+doc["drawIndexedCount"]<=8192
         and all(r["sequence"]==r["drawOrdinal"]==i for i,r in enumerate(rows,1)),"绘制选择、Present 或完整覆盖不足。")
    row=rows[ordinal-1];c=row["pixelCapture"];ident=row["identity"];p=c["conditionalPacket"]
    expected_status="captured_frozen_stencil_inputs" if stencil else "captured_frozen_inputs"
    need(isinstance(p,dict) and p.get("status")==expected_status,
         "本笔原生冻结结果："+str(p.get("status","missing") if isinstance(p,dict) else "missing")+"。")
    need(row["type"] in ("draw","draw_indexed") and row["drawThreadId"]==doc["sampledPresentThreadId"]
         and ident["status"]=="complete" and ident["vsId"]>0 and ident["psId"]>0 and ident["predicated"] is False
         and row["psSlotsReflected"] is True and len(ident["renderTargets"])==1 and len(ident["colorWriteMasks"])==8
         and ident["colorWriteMasks"][0]==row["writeMask"] and len({s["slot"] for s in ident["psSrvs"]})==len(ident["psSrvs"])==row["boundPsViews"],
         "绘制管线身份不完整。")
    need("drawPacket" not in c and p["packetBudgetBytes"]==48*1024**2 and p["schema"]=="frozen-draw-inputs-diagnostic-v1"
         and p.get("stencilDiagnostic",False) is stencil
         and p["inputsFrozen"] is True and p["sceneIndependence"]=="unverified","条件诊断包缺失或标记不符。")
    target=ident["renderTargets"][0];pipeline=c["pipelineConstraints"]
    depth=ident["depthStencil"]
    need(all(pipeline["depthStencil"][k]==depth[k] for k in
             ("bound","viewFormat","viewFlags","defaultState","depthTestEnabled","stencilTestEnabled","depthMayWrite","stencilMayWrite"))
         and depth["depthMayWrite"] is False and depth["stencilMayWrite"] is stencil,
         "管线中的深度或模板写入状态不符。")
    rule="first_matching_session_draw_key" if pair.get("requestedKey") is not None else "requested_direct_draw_ordinal"
    need(c["status"]=="captured" and c["captureRule"]==rule and c["stage"]=="draw_rt0_before_after" and c["forwarded"] is True
         and c["layout"]=="rgba16f" and c["srgb"] is False and c["rtIndex"]==target["slot"]==0 and c["sampleCount"]==1
         and c["viewFormat"]==10 and c["resourceFormat"] in (9,10) and c["mipSlice"]==c["arraySlice"]==0
         and min(c["identityViewId"],c["identityResourceId"])>0 and pipeline["context"]=="immediate"
         and pipeline["predicationBound"] is False and pipeline["colorTargetSlots"]==[0] and pipeline["colorTargetCount"]==1
         and pipeline["inspectedOutputUavSlots"]==64 and pipeline["streamOutputSlots"]==pipeline["outputUavSlots"]==[],
         "原始 FP16 目标或立即上下文无法核对。")
    for k1,k2 in zip(("identityViewId","identityResourceId","targetWidth","targetHeight","mipSlice","arraySlice","viewFormat","resourceFormat","sampleCount"),
                     ("viewId","resourceId","width","height","firstMip","firstSlice","viewFormat","resourceFormat","sampleCount")):
        need(c[k1]==target[k2],"选中绘制与 RT0 资源不符。")
    crop={k:c[k] for k in CROP};tw,th,x,y,w,h=crop.values()
    need(all(type(a) is int for a in crop.values()) and 0<w<=512 and 0<h<=512 and w<=tw<=8192 and h<=th<=8192 and
         0<=x<=tw-w and 0<=y<=th-h and c["rowBytes"]==8*w,"采样范围或步长错误。")
    suffix={"packet":"conditional.packet","before":"before.rgba16f","after":"after.rgba16f"}
    names=dict(packet=p["file"],before=c["beforeFile"],after=c["afterFile"])
    hashes=dict(packet=p["sha256"],before=p["beforeSha256"],after=p["afterSha256"])
    limits={"before":w*h*8,"after":w*h*8,"packet":p["packetBudgetBytes"]}
    if stencil:
        post_size=tw*th*4
        need(p.get("mergeable") is False and 0<post_size<p["packetBudgetBytes"],"模板诊断标记或整幅深度模板大小不符。")
        limits["packet"]-=post_size
        limits["postDepthStencil"]=post_size
        names["postDepthStencil"]=p["postDepthStencilFile"]
        hashes["postDepthStencil"]=p["postDepthStencilSha256"]
        suffix.update(packet="stencil.packet",postDepthStencil="post.d24s8")
    need(all(k+"Sha256" not in c or hashes[k]==c[k+"Sha256"] for k in ("before","after")),"前后平面的采集摘要不匹配。")
    data={}
    for kind,name in names.items():
        need(name==f"{report.name}.draw-{ordinal}."+suffix[kind] and is_digest(hashes[kind]),"文件名或原始 SHA-256 不符。")
        path=report.parent/name
        need(path.resolve(strict=True)==path and path.is_file(),"样本路径指向目录外。")
        data[kind]=read_limited(path,limits[kind])
        need(sha256(data[kind]).hexdigest()==hashes[kind] and (kind=="packet" or len(data[kind])==limits[kind]),"文件摘要或尺寸不符。")
    observed=packet_inventory(data["packet"],row,c,stencil)
    check_inventory(observed,p,row)
    source=dict(report=report.name,reportSha256=sha256(raw).hexdigest(),session=session,present=doc["present"],
                processId=doc["processId"],ordinal=ordinal,crop=crop,selectedBy=rule,requestedKey=pair.get("requestedKey"),
                files=names,sha256=hashes,adapterLuid=observed["adapterLuid"],packetVersion=observed["version"],
                producerInventory=p["inventory"],vertexShaderId=ident["vsId"],pixelShaderId=ident["psId"])
    if stencil:
        from stencil_review import verify_capture
        stamp=re.fullmatch(r"draws-([1-9][0-9]*)-([1-9][0-9]*)(?:-shot-([1-9][0-9]*))?\.json",report.name)
        need(stamp and int(stamp[1])==doc["processId"] and int(stamp[3] or "1")==doc["sessionShot"],
             "报告文件与采集进程、取样序号不符。")
        need((depth["width"],depth["height"])==(tw,th),"模板表面与完整画幅的几何尺寸不同。")
        source["sessionShot"]=doc["sessionShot"]
        source["nativeChangedRgb"]=c["rgbByteChangedPixels"]
        source.update(verify_capture(data["packet"],observed,p,depth,post_size))
    return source,data


def review(report,output,replay,trusted,stencil=False):
    report=disk_path(report).resolve(strict=True);output=disk_path(output);replay=replay.resolve(strict=True)
    need(not output.exists(),"请选择新目录。")
    source,data=checked_source(report,stencil)
    need(is_digest(trusted) and digest(replay)==trusted,"回放工具不匹配。")
    with TemporaryDirectory() as tmp:
        work=Path(tmp);tool=work/"replay_draw_packet.exe"
        shutil.copyfile(replay,tool);need(digest(tool)==trusted,"回放工具复制错误。")
        for k in data:(work/k).write_bytes(data[k])
        dest=work/"measured"
        args=[tool]
        if stencil:
            args.append("--verify-stencil")
        args.extend((work/"packet",work/"before",work/"after"))
        if stencil:
            args.append(work/"postDepthStencil")
        result=subprocess.run([*args,dest],cwd=work,timeout=90,capture_output=True)
        need(result.returncode==0,"冻结原底回放失败："+result.stderr.decode(errors="replace")[-180:])
        baseline=read_limited(dest/"original.rgba16f",len(data["after"]))
        meta=parse_json(read_limited(dest/"result.json",16384))
        need(baseline==data["after"],"四通道原底像素不一致。")
        if stencil:
            from stencil_review import verify_replay
            extra=verify_replay(data,source,meta,read_limited(dest/"post.d24s8",len(data["postDepthStencil"])))
        else:
            need(meta["status"]=="baseline_exact" and meta["stage"]=="single_draw_rt0_linear"
                 and meta["sequence"]==source["ordinal"] and (meta["width"],meta["height"])==(source["crop"]["width"],source["crop"]["height"])
                 and meta["nativeAfterComparedBytes"]==len(data["after"]),"四通道原底像素不一致。")
    need(digest(report)==source["reportSha256"] and all(digest(report.parent/name)==source["sha256"][k] for k,name in source["files"].items()),
         "源文件在核对期间被替换。")
    receipt=dict(schema=SCHEMA,status="conditional_on_frozen_inputs",sceneIndependence="unverified",source=source,
                 trustedReplaySha256=trusted,replayAdapterSelection="captured_luid",nativeAfterComparedBytes=len(baseline),
                 replayOriginalSha256=sha256(baseline).hexdigest(),sceneChangeTested=False)
    if stencil:
        receipt.update(extra)
    output.parent.mkdir(exist_ok=True,parents=True)
    with TemporaryDirectory(dir=output.parent) as staging:
        product=Path(staging)/"review";product.mkdir()
        (product/"receipt.json").write_text(json.dumps(receipt,indent=2,ensure_ascii=False)+"\n",encoding="utf8")
        need(not output.exists(),"输出目录已存在。");product.rename(output)
    return receipt


def main(stencil=False):
    if not sys.stderr.isatty():
        sys.stderr.reconfigure(encoding="utf-8")
    description="Compare the original RGBA and full post-draw D24S8 after two reset GPU replays." if stencil else __doc__
    p=argparse.ArgumentParser(description=description);p.add_argument("report",type=Path);p.add_argument("-o","--output",required=True,type=Path)
    frozen=getattr(sys,"frozen",False)
    if not frozen:
        p.add_argument("--replay",required=True,type=Path);p.add_argument("--trusted-replay-sha256",required=True)
    a=p.parse_args()
    try:
        if frozen:
            exe=Path(sys.executable).resolve(strict=True)
            marker=parse_json(read_limited(exe.parent/"draw-review-capabilities.json",32768))
            flag="conditionalFrozenStencilV1" if stencil else "conditionalFrozenOriginalV1"
            need(marker["protocol"]=="draw-pair-review-v1" and marker[flag] is True
                 and digest(exe)==marker["exeSha256"],"整理工具与配套标记不匹配。")
            replay=exe.parent/"replay_draw_packet.exe"
            trusted=marker["replayExeSha256"]
        else:
            replay=a.replay;trusted=a.trusted_replay_sha256
        r=review(a.report,a.output,replay,trusted,stencil)
        print(json.dumps(dict(status=r["status"],sceneIndependence=r["sceneIndependence"],sourceSha256=r["source"]["reportSha256"],
                              receiptSha256=digest(disk_path(a.output)/"receipt.json"))))
    except (OSError,TypeError,ValueError,KeyError,IndexError,struct.error,subprocess.SubprocessError) as e:p.exit(1,str(e)+"\n")
    return 0


if __name__=="__main__":raise SystemExit(main())
