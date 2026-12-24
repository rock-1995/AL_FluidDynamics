"""Rebuild GunWash.bundle on Windows. Usage: python build_wash.py <game-root>

Requires UnityPy. Reuse AL's installed Unity 6000 D3D11 serialized parameter
layout. Both executable shader stages are compiled here from GunWash.hlsl.
No scene objects, materials, game shader programs or textures are packaged.
"""
import copy
import ctypes as ct
from pathlib import Path
import struct
import sys
import UnityPy
from UnityPy.helpers.CompressionHelper import decompress_lz4, compress_lz4

here = Path(__file__).resolve().parent
shader_name = "Hidden/ALFluidDynamics/GunWash"
src = (here / "GunWash.hlsl").read_bytes()

def compile_hlsl(entry, profile):
    dll = ct.WinDLL('d3dcompiler_47')
    code = ct.c_void_p()
    errors = ct.c_void_p()
    def blob(p):
        table = ct.cast(p, ct.POINTER(ct.POINTER(ct.c_void_p))).contents
        data = ct.WINFUNCTYPE(ct.c_void_p, ct.c_void_p)(table[3])(p)
        length = ct.WINFUNCTYPE(ct.c_size_t, ct.c_void_p)(table[4])(p)
        return ct.string_at(data, length)
    hr = dll.D3DCompile(src, len(src), None, None, None, entry, profile, 1 << 15, 0,
                        ct.byref(code), ct.byref(errors))
    if hr:
        raise RuntimeError(blob(errors))
    return blob(code)

def unpack(m, i):
    data = bytes(m.compressedBlob)
    blocks = [decompress_lz4(data[o:o+c], n) for o,c,n in
              zip(m.offsets[0],m.compressedLengths[0],m.decompressedLengths[0])]
    off,size,block = struct.unpack_from('<3I',blocks[0],4+12*i)
    return blocks[block][off:off+size]

def replace_binary(old, code):
    idx = old.index(b'DXBC')
    length = struct.unpack_from('<I', old, idx+24)[0]
    assert struct.unpack_from('<I',old,idx-42)[0] == length+38
    result = old[:idx-42] + struct.pack('<I',len(code)+38) + old[idx-38:idx] + code
    return result + bytes(-len(result)%4) + old[(idx+length+3)&~3:]

def make_shader():
    env = UnityPy.load(str(game/'AmanatsuLocation_Data/globalgamemanagers.assets'))
    record = next(o for o in env.objects if o.type.name == 'Shader' and
                  o.read().m_ParsedForm.m_Name == 'Hidden/FluidFlow/Fluid/Simulate')
    m = record.read()
    shader = m.m_ParsedForm
    p = shader.m_SubShaders[0].m_Passes[0]
    shader.m_Name = shader_name
    shader.m_KeywordNames = []
    shader.m_KeywordFlags = []
    p.m_SerializedKeywordStateMask = []
    p.m_SerializedDynamicBranchKeywordMask = []
    properties = shader.m_PropInfo.m_Props
    names = {4:'_GunWater',9:'_GunMode'}
    p.m_NameIndices = sorted((names.get(idx,key),idx) for key,idx in p.m_NameIndices)
    for idx, key in names.items():
        prop = copy.deepcopy(properties[0])
        prop.m_Name = prop.m_Description = key
        prop.m_Type = 4 if idx==4 else 2
        properties.append(prop)
    parts = []
    for stage, entry, profile in [(p.progVertex,b'VS',b'vs_4_0'),(p.progFragment,b'PS',b'ps_4_0')]:
        variant = stage.m_PlayerSubPrograms[3][0]
        params = unpack(m, stage.m_ParameterBlobIndices[3][0])
        code = replace_binary(unpack(m,variant.m_BlobIndex),compile_hlsl(entry,profile))
        variant.m_BlobIndex = len(parts)+1
        stage.m_SerializedKeywordStateMask = []
        stage.m_PlayerSubPrograms = [[],[],[],[variant]]
        stage.m_ParameterBlobIndices = [[],[],[],[len(parts)]]
        parts += [params, code]
    index = struct.pack('<I',len(parts))
    payload = b''
    for part in parts:
        index += struct.pack('<III',4+12*len(parts)+len(payload),len(part),0)
        payload += part
    buf = index + payload
    data = compress_lz4(buf)
    m.offsets = [[0]]
    m.compressedLengths = [[len(data)]]
    m.decompressedLengths = [[len(buf)]]
    m.compressedBlob = list(data)
    m.m_Dependencies = []
    m.m_NonModifiableTextures = []
    m.save()
    return record.data

def package():
    # Use the same UnityFS version and type trees as AL.
    bundle = UnityPy.load(str(game/'lib/chara/head/head_16.unity3d')).file
    contents = next(iter(bundle.files.values()))
    asset = next(o for o in contents.objects.values() if o.type.name == 'AssetBundle')
    shader = next(o for o in contents.objects.values() if o.type.name == 'Shader')
    info = asset.read()
    info.m_Name = info.m_AssetBundleName = 'al_fluiddynamics_gunwash'
    ptr = copy.copy(info.m_PreloadTable[0])
    ptr.m_FileID, ptr.m_PathID = 0, 2
    entry = copy.copy(info.m_Container[0][1])
    entry.preloadIndex, entry.preloadSize, entry.asset = 0, 1, ptr
    info.m_Container = [('assets/gunwash.shader',entry)]
    info.m_PreloadTable = [ptr]
    info.m_Dependencies = []
    info.save()
    shader.set_raw_data(make_shader())
    asset.path_id, shader.path_id = 1, 2
    contents.objects = {1:asset, 2:shader}
    contents.types = [asset.serialized_type,shader.serialized_type]
    asset.type_id, shader.type_id = 0, 1
    contents.externals, contents.script_types, contents.ref_types = [],[],[]
    bundle.files = {'CAB-52ecbf9d6d79437a826f12ea7d08877f':contents}
    out = here / 'GunWash.bundle'
    out.write_bytes(bundle.save(packer='lz4'))
    env = UnityPy.load(str(out))
    obj = env.container['assets/gunwash.shader'].read()
    assert obj.m_ParsedForm.m_Name == shader_name
    for i, stage, profile in [(1,b'VS',b'vs_4_0'),(3,b'PS',b'ps_4_0')]:
        assert compile_hlsl(stage,profile) in unpack(obj,i)
    print(out.name, out.stat().st_size, 'bytes')

if __name__ == '__main__':
    if len(sys.argv) < 2:
        sys.exit("Usage: python build_wash.py <game-root>")
    game = Path(sys.argv[1])
    package()
