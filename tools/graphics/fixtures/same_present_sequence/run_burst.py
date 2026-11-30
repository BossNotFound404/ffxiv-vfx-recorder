"""Test the production four-Present arm in a separately compiled animated D3D11 fixture."""
import argparse
from hashlib import sha256
import importlib.util
import json
from pathlib import Path
import subprocess

HERE = Path(__file__).resolve().parent
BASE = HERE.parent/"same_present_multikey"


def replace_once(text, old, new):
    if text.count(old) != 1:
        raise ValueError("Unexpected source fixture version near "+old[:60])
    return text.replace(old,new)


def build_fixture(build):
    build.mkdir()
    host=(BASE/"fixture.cpp").read_text(encoding="utf-8")
    host=replace_once(host,"int last = -1;",'''D3D11_BUFFER_DESC desc{};
        desc.ByteWidth=16; desc.BindFlags=D3D11_BIND_CONSTANT_BUFFER;
        ComPtr<ID3D11Buffer> phaseCb;
        check(device->CreateBuffer(&desc,nullptr,&phaseCb),"phase CB");
        auto *phaseBuffer=phaseCb.Get(); context->PSSetConstantBuffers(0,1,&phaseBuffer);
        int last=-1, lastProof=-1;
        unsigned renderCount=0;''')
    host=replace_once(host,"const bool record = last != mode;",'''int proof=-1;
            std::ifstream("proof-phase.txt") >> proof;
            const int phaseIndex=proof>=0 ? proof : static_cast<int>(renderCount++ % 4u);
            const float phase[4]={static_cast<float>(phaseIndex),0,0,0};
            context->UpdateSubresource(phaseBuffer,0,nullptr,phase,0,0);
            const bool record=last!=mode || (proof>=0 && lastProof!=proof);''')
    host=replace_once(host,'"direct-" + std::to_string(mode);','''proof>=0
                ? std::string(mode==17?"holdout-":"reference-")+std::to_string(proof)
                : "direct-"+std::to_string(mode);''')
    host=replace_once(host,'last = mode;', 'last=mode; lastProof=proof;')
    host=replace_once(host,'Sleep(16);','Sleep(25 + 3*(phaseIndex%3));')
    (build/"fixture.cpp").write_text(host)
    shader=(BASE/"fixture.hlsl").read_text()
    for name,x,y in (("sparkForeground",6,2),("smokeForeground",-8,3),
                     ("crackForeground",4,-3),("groundHoldout",11,5)):
        signature=f"float4 {name}(float4 p : SV_Position) : SV_Target {{"
        shader=replace_once(shader,signature,signature+f"\n    p.xy += phase.x * float2({x},{y});")
    (build/"fixture.hlsl").write_text("cbuffer Animation : register(b0) { float4 phase; };\n"+shader)
    subprocess.run(["cl","/nologo","/std:c++17","/EHsc","/O2","/utf-8","fixture.cpp","/link",
                    "d3d11.lib","dxgi.lib","user32.lib","d3dcompiler.lib","/out:fixture.exe"],cwd=build,check=True)


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def capture(args):
    out=args.output.resolve(); out.mkdir(parents=True,exist_ok=False)
    build=out/"build"; build_fixture(build)
    spec=importlib.util.spec_from_file_location("multikey_fixture",BASE/"run_fixture.py")
    harness=importlib.util.module_from_spec(spec);spec.loader.exec_module(harness)
    harness.HERE=build
    captures=out/"native"
    with harness.launch(captures,build/"fixture.exe",args,True) as (s,_):
        keys=s.keys(16);harness.check(len(keys)==3,"Expected three distinct families")
        path,ready=s.ready()
        harness.write_signal(Path(str(path)+".arm"),ready["token"]+":draw-keys-burst-packet:"+",".join(keys))
        index=captures/("clip-"+ready["token"]+".json")
        def closed():
            failure=index.with_name(index.stem+".failed.json")
            if failure.exists():
                raise RuntimeError(failure.read_text(encoding="utf-8"))
            if (captures/(index.name+".closed")).exists():return json.loads(index.read_bytes())
        clip=harness.await_value(s.process,closed,"the native four-Present closure",seconds=20)
        for mode,tag in ((16,"reference"),(17,"holdout")):
            s.mode(mode)
            for phase in range(4):
                harness.write_signal(captures/"proof-phase.txt",str(phase))
                harness.await_value(s.process,lambda: True if (captures/f"{tag}-{phase}.ready").exists() else None,
                                    f"{tag} phase {phase}")
    confirm_phases(out,index)
    return index


def confirm_phases(out,index):
    captures=index.parent
    clip=json.loads(index.read_bytes())
    def check(value,reason):
        if not value: raise ValueError(reason)
    mapping=[]
    markers=("before","crack","spark","after")
    for row in clip["frames"]:
        report=captures/row["report"]
        check(row["sha256"]==digest(report),"Native report digest changed")
        raw=json.loads(report.read_bytes())
        selected=[raw["events"][j-1]["pixelCapture"] for j in raw["drawMulti"]["selectedOrdinals"]]
        check(len(selected)==3,"Expected three actual selected draws")
        measured=[digest(captures/selected[0]["beforeFile"])]
        measured.extend(digest(captures/r["afterFile"]) for r in selected)
        matching=[p for p in range(4) if measured==[digest(captures/f"reference-{p}.{tag}.rgba16f") for tag in markers]]
        check(len(matching)==1,"Native sampled before/after do not identify one actual reference phase")
        mapping.append(matching[0])
    check(all(b==(a+1)%4 for a,b in zip(mapping,mapping[1:])) and len(set(mapping))==4,
                  "Fixture animation did not advance once per native Present")
    report=dict(schema="independent-animation-phase-map-v1",clipSha256=digest(index),phases=mapping,
                nativeSha256=digest(captures/"FFxivGreenScreenDrawProbe.addon64"),fixtureExeSha256=digest(captures/"ffxiv_dx11.exe"),
                fixtureHlslSha256=digest(captures/"fixture.hlsl"),referenceAllFourStagesByteExact=True)
    (out/"phase-map.json").write_text(json.dumps(report,indent=2),encoding="utf-8")


if __name__=="__main__":
    p=argparse.ArgumentParser(description=__doc__);p.add_argument("output",type=Path)
    p.add_argument("--addon",required=True,type=Path);p.add_argument("--reshade",required=True,type=Path)
    a=p.parse_args();a.addon=a.addon.resolve(strict=True);a.reshade=a.reshade.resolve(strict=True)
    print(capture(a))
