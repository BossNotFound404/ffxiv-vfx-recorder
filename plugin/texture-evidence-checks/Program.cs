using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lumina;
using VfxRecorder;

if (args.Length >= 3)
{
    using var game = new GameData(args[0]);
    string build = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0]))!, "ffxivgame.ver")).Trim();
    foreach (string path in args.Skip(2))
    {
        var proof = await AuthoredTextureManifest.CreateAsync(path, build, args[1],
            (name, _) => Task.FromResult(game.GetFile(name)?.Data), CancellationToken.None);
        Console.WriteLine(JsonSerializer.Serialize(proof));
    }
    return;
}
if (args.Length != 0) throw new ArgumentException("Use zero arguments for fixtures, or SQPACK OUTPUT_DIRECTORY AVFX_PATH [AVFX_PATH ...].");
string folder = Directory.CreateTempSubdirectory("authored-texture-").FullName;
try
{
    const string asset = "vfx/test/eff/example.avfx", path = "vfx/test/texture/fixture.atex";
    var bc = new byte[96];
    BinaryPrimitives.WriteUInt32LittleEndian(bc,0x800000); BinaryPrimitives.WriteUInt32LittleEndian(bc.AsSpan(4),0x3420);
    BinaryPrimitives.WriteUInt16LittleEndian(bc.AsSpan(8),4); BinaryPrimitives.WriteUInt16LittleEndian(bc.AsSpan(10),4);
    BinaryPrimitives.WriteUInt16LittleEndian(bc.AsSpan(12),1); bc[14]=2;
    BinaryPrimitives.WriteUInt32LittleEndian(bc.AsSpan(28),80); BinaryPrimitives.WriteUInt32LittleEndian(bc.AsSpan(32),88);
    for (int i=80; i<96; i++) bc[i]=(byte)i;
    var raw=new Dictionary<string,byte[]> { [path]=bc, ["vfx/test/texture/short.atex"]=bc[..83] };
    byte[] malformedRef=Chunk(0x12345678,Encoding.UTF8.GetBytes(path+"\0"));
    var entries=new[]{path,path,"vfx/test/texture/short.atex","vfx/test/texture/missing.atex"}
        .Select(p=>Chunk(0x00546578,Encoding.UTF8.GetBytes(p+"\0"))).Append(Chunk(0x00546578,malformedRef));
    raw[asset]=Chunk(0x41564658,entries.SelectMany(b=>b).ToArray());
    int reads=0;
    Task<byte[]?> Read(string name,CancellationToken token) { if(name==path) reads++;return Task.FromResult(raw.GetValueOrDefault(name)); }
    var manifest=await AuthoredTextureManifest.CreateAsync(asset,"fixture",folder,Read,default);
    Check(manifest.TotalSlots==5 && manifest.ComparableSlots==2 && reads==1,"Texture slots and cache.");
    var encoded=File.ReadAllBytes(manifest.Path);
    Check(Convert.ToHexStringLower(SHA256.HashData(encoded))==manifest.Sha256,"Published manifest digest.");
    using var doc=JsonDocument.Parse(encoded);
    var slots=doc.RootElement.GetProperty("assets")[0].GetProperty("slots");
    var mips=slots[0].GetProperty("texture").GetProperty("mips");
    Check(mips.GetArrayLength()==2 && mips[1].GetProperty("sha256").GetString()==Convert.ToHexStringLower(SHA256.HashData(bc[88..])),"Raw mip bytes.");
    Check(slots[2].GetProperty("reason").GetString()=="truncated-or-overlapping-mip" && slots[3].GetProperty("reason").GetString()=="missing-texture"
        && slots[4].GetProperty("reason").GetString()=="unrecognized-texture-reference","Unknown, malformed and missing textures retained.");
    var repeat=await AuthoredTextureManifest.CreateAsync(asset,"fixture",folder,Read,default);
    Check(repeat.Path==manifest.Path,"Hash-addressed repeat.");
    Console.WriteLine("Texture manifest fixtures passed.");
}
finally { Directory.Delete(folder,true); }

static byte[] Chunk(uint id,byte[] bytes)
{
    var result=new byte[8+((bytes.Length+3)&~3)];
    BinaryPrimitives.WriteUInt32LittleEndian(result,id);BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4),(uint)bytes.Length);
    bytes.CopyTo(result,8);return result;
}
static void Check(bool test,string message) { if(!test) throw new InvalidDataException(message); }
