"""Build StrandD.bundle on Windows with Python, UnityPy and d3dcompiler_47.

Run python build_strand.py <game-root> only when changing the HLSL. Normal
plugin builds embed the prebuilt bundle. Both programs are compiled from the
adjacent sources. The installed player supplies serialization and binding
layouts for its Unity version. Nothing is written to the game directory.
"""
import argparse
from copy import copy
import ctypes as ct
from pathlib import Path
import struct
import UnityPy
from UnityPy.helpers.CompressionHelper import compress_lz4, decompress_lz4


HERE = Path(__file__).resolve().parent
SHADER = 'Hidden/ALFluidDynamics/StrandD'
ASSET = 'assets/strandd.shader'
GUID = '260c8a9b5b724dec86b76b320074f55d'
CAB = 'CAB-23d0ee39b5994d2e836b93e663eec900'
SLOTS = {
    16: '_StrandColor',
    32: '_StrandWhite',
    48: '_StrandOptics',
    64: '_StrandScene',
}


def u32(*values):
    return struct.pack('<' + 'I' * len(values), *values)


def compile_program(path, profile):
    def consume(obj):
        table = ct.cast(obj, ct.POINTER(ct.POINTER(ct.c_void_p))).contents
        try:
            data = ct.WINFUNCTYPE(ct.c_void_p, ct.c_void_p)(table[3])(obj)
            size = ct.WINFUNCTYPE(ct.c_size_t, ct.c_void_p)(table[4])(obj)
            return ct.string_at(data, size)
        finally:
            ct.WINFUNCTYPE(ct.c_ulong, ct.c_void_p)(table[2])(obj)

    src = path.read_bytes()
    code, error = ct.c_void_p(), ct.c_void_p()
    status = ct.WinDLL('d3dcompiler_47').D3DCompile(
        src, ct.c_size_t(len(src)), path.name.encode(), None, None, b'main',
        profile, 1 << 15, 0, ct.byref(code), ct.byref(error))
    msg = consume(error).decode(errors='replace') if error else ''
    if status:
        raise RuntimeError(msg)
    if msg:
        print(msg)
    return consume(code)


def signature(code, tag):
    """Match the actual DXBC register order, even for unused PS inputs."""
    count = struct.unpack_from('<I', code, 28)[0]
    for offset in struct.unpack_from(f'<{count}I', code, 32):
        if code[offset:offset+4] != tag:
            continue
        data = code[offset+8:]
        result = []
        for i in range(struct.unpack_from('<I', data)[0]):
            name, idx, system, ty, reg, mask = struct.unpack_from('<5IB', data, 8 + 24*i)
            semantic = data[name:data.index(b'\0', name)].upper()
            result.append((semantic, idx, system, ty, reg, mask))
        return result
    raise ValueError(f'Missing {tag!r} signature')


def unpack(shader):
    blob = bytes(shader.compressedBlob)
    blocks = [decompress_lz4(blob[o:o+c], n) for o, c, n in zip(
        shader.offsets[0], shader.compressedLengths[0], shader.decompressedLengths[0])]
    parts = []
    for i in range(struct.unpack_from('<I', blocks[0])[0]):
        offset, size, segment = struct.unpack_from('<3I', blocks[0], 4 + 12*i)
        parts.append(blocks[segment][offset:offset+size])
    return parts


def pack(shader, parts):
    header = u32(len(parts))
    payload = b''
    for part in parts:
        header += u32(4 + 12*len(parts) + len(payload), len(part), 0)
        payload += part
    raw = header + payload
    packed = compress_lz4(raw)
    shader.offsets = [[0]]
    shader.compressedLengths = [[len(packed)]]
    shader.decompressedLengths = [[len(raw)]]
    shader.compressedBlob = list(packed)


def payload(part):
    start = part.index(b'DXBC')
    size = struct.unpack_from('<I', part, start+24)[0]
    assert struct.unpack_from('<I', part, start-42)[0] == size + 38
    return part[start:start+size]


def add_stage(stage, donor, parts, index, code, vertex):
    variants = stage.m_PlayerSubPrograms[3]
    i = next(i for i, v in enumerate(variants) if v.m_BlobIndex == index)
    variant = variants[i]
    params = donor[stage.m_ParameterBlobIndices[3][i]]
    record = donor[index]
    original = payload(record)
    start = record.index(original)
    # Unity 6 program envelope, D3D resource counts and vertex channel map.
    # No imported executable program or keyword string is copied.
    d3d = record[start-38:start]
    tail = record[(start + len(original) + 3) & ~3:]
    if vertex:
        assert signature(code, b'ISGN') == signature(original, b'ISGN')
        assert b'unity_ObjectToWorld' in params and b'unity_WorldToObject' in params
    else:
        # Keep t1/s0 for the global camera image. Remove the unused normal map
        # and its sampler while retaining the two-slot D3D texture range.
        normal = u32(3, 7) + b'_normal\0' + u32(0, 0, 1, 4)
        scene = u32(20) + b'_CameraOpaqueTexture' + u32(0, 1, 0, 4)
        assert params.count(normal + scene) == 1
        assert b'_CameraOpaqueTexture_TexelSize' in params
        params = params.replace(normal + scene, u32(2) + scene)
        assert d3d[:4] == bytes((2, 2, 2, 2))
        d3d = bytes((2, 2, 2, 1)) + d3d[4:]
    body = d3d + code
    compiled = record[:24] + u32(0, len(body)) + body
    compiled += bytes(-len(compiled) % 4) + tail
    variant.m_BlobIndex = len(parts) + 1
    variant.m_KeywordIndices = []
    stage.m_SerializedKeywordStateMask = []
    stage.m_PlayerSubPrograms = [[], [], [], [variant]]
    stage.m_ParameterBlobIndices = [[], [], [], [len(parts)]]
    parts.extend([params, compiled])


def make_shader(game, vs, ps):
    env = UnityPy.load(str(game / 'AmanatsuLocation_Data/globalgamemanagers.assets'))
    obj = next(o for o in env.objects if o.type.name == 'Shader'
               and o.read().m_ParsedForm.m_Name == 'AL/Obi')
    shader = obj.read()
    assert shader.platforms == [4]
    donor = unpack(shader)
    for i, word in enumerate(struct.unpack('<4I', bytes.fromhex(GUID))):
        setattr(shader.m_AssetGUID, f'data_{i}_', word)
    shader.m_Dependencies = []
    shader.m_NonModifiableTextures = []
    form = shader.m_ParsedForm
    form.m_Name = SHADER
    form.m_FallbackName = form.m_CustomEditorName = ''
    form.m_CustomEditorForRenderPipelines = []
    form.m_Dependencies = []
    form.m_KeywordNames = []
    form.m_KeywordFlags = []
    sub = form.m_SubShaders[0]
    form.m_SubShaders = [sub]
    forward = next(p for p in sub.m_Passes if p.m_State.m_Name == 'Forward')
    sub.m_Passes = [forward]
    sub.m_Tags.tags = [('Queue', 'Transparent'), ('RenderPipeline', 'UniversalPipeline'),
                       ('RenderType', 'Transparent'), ('UniversalMaterialType', 'Unlit')]
    forward.m_HasInstancingVariant = False
    forward.m_SerializedKeywordStateMask = []
    forward.m_SerializedDynamicBranchKeywordMask = []
    state = forward.m_State
    state.m_Tags.tags = [('LightMode', 'UniversalForward')] + sub.m_Tags.tags
    blend = state.rtBlend0
    for field, value in [(state.zWrite, 0), (state.zTest, 4), (state.culling, 2),
                         (blend.srcBlend, 1), (blend.destBlend, 10),
                         (blend.srcBlendAlpha, 1), (blend.destBlendAlpha, 10),
                         (blend.blendOp, 0), (blend.blendOpAlpha, 0), (blend.colMask, 15)]:
        field.name, field.val = '<noninit>', float(value)
    names = dict(forward.m_NameIndices)
    material = next(c for c in forward.progFragment.m_CommonParameters.m_ConstantBuffers
                    if c.m_NameIndex == names['UnityPerMaterial'])
    assert material.m_Size == 128
    material.m_VectorParams = [p for p in material.m_VectorParams if p.m_Index in SLOTS]
    indices = [(key, idx) for key, idx in forward.m_NameIndices if idx < 11]
    for vector in material.m_VectorParams:
        vector.m_NameIndex = len(indices)
        indices.append((SLOTS[vector.m_Index], vector.m_NameIndex))
    forward.m_NameIndices = sorted(indices)
    prop = next(p for p in form.m_PropInfo.m_Props if p.m_Name == '_FluidColor')
    form.m_PropInfo.m_Props = []
    for key in SLOTS.values():
        vector = copy(prop)
        vector.m_Type = 1  # Vector, never subject to property color conversion.
        vector.m_Name = vector.m_Description = key
        vector.m_Attributes = []
        vector.m_DefValue_0_ = vector.m_DefValue_1_ = 0
        vector.m_DefValue_2_ = vector.m_DefValue_3_ = 0
        form.m_PropInfo.m_Props.append(vector)
    parts = []
    add_stage(forward.progVertex, donor, parts, 6, vs, True)
    add_stage(forward.progFragment, donor, parts, 39, ps, False)
    pack(shader, parts)
    shader.save()
    return obj.data


def package(game, data):
    # This file provides the UnityFS and serialized type schemas only.
    bundle = UnityPy.load(str(game / 'lib/chara/head/head_16.unity3d')).file
    stream = next(iter(bundle.files.values()))
    asset = next(o for o in stream.objects.values() if o.type.name == 'AssetBundle')
    shader = next(o for o in stream.objects.values() if o.type.name == 'Shader')
    info = asset.read()
    info.m_Name = info.m_AssetBundleName = 'al_fluiddynamics_strandd'
    ref = copy(info.m_PreloadTable[0])
    ref.m_FileID, ref.m_PathID = 0, 2
    entry = copy(info.m_Container[0][1])
    entry.preloadIndex, entry.preloadSize, entry.asset = 0, 1, ref
    info.m_Container = [(ASSET, entry)]
    info.m_PreloadTable = [ref]
    info.m_Dependencies = []
    info.save()
    shader.set_raw_data(data)
    asset.path_id, shader.path_id = 1, 2
    stream.objects = {1: asset, 2: shader}
    stream.types = [asset.serialized_type, shader.serialized_type]
    asset.type_id, shader.type_id = 0, 1
    stream.externals, stream.script_types, stream.ref_types = [], [], []
    bundle.files = {CAB: stream}
    return bundle.save(packer='lz4')


def verify(blob, vs, ps):
    # Check the final serialized file instead of the in-memory input objects.
    env = UnityPy.load(blob)
    assert list(env.file.files) == [CAB]
    assert sorted(o.type.name for o in env.objects) == ['AssetBundle', 'Shader']
    assert list(env.container) == [ASSET]
    shader = env.container[ASSET].read()
    assert not shader.m_Dependencies and not shader.m_NonModifiableTextures
    form = shader.m_ParsedForm
    assert form.m_Name == SHADER and not form.m_KeywordNames
    assert {p.m_Name: p.m_Type for p in form.m_PropInfo.m_Props} == {k: 1 for k in SLOTS.values()}
    sub, = form.m_SubShaders
    assert dict(sub.m_Tags.tags)['Queue'] == 'Transparent'
    forward, = sub.m_Passes
    state = forward.m_State
    assert dict(state.m_Tags.tags)['LightMode'] == 'UniversalForward'
    assert (state.zWrite.val, state.zTest.val, state.culling.val) == (0, 4, 2)
    rt = state.rtBlend0
    assert (rt.srcBlend.val, rt.destBlend.val, rt.srcBlendAlpha.val, rt.destBlendAlpha.val) == (1, 10, 1, 10)
    names = {i: k for k, i in forward.m_NameIndices}
    material = next(c for c in forward.progFragment.m_CommonParameters.m_ConstantBuffers
                    if names[c.m_NameIndex] == 'UnityPerMaterial')
    assert {v.m_Index: names[v.m_NameIndex] for v in material.m_VectorParams if v.m_Dim == 4} == SLOTS
    parts = unpack(shader)
    assert len(parts) == 4
    for n, stage, program in [(0, forward.progVertex, vs), (2, forward.progFragment, ps)]:
        variant, = stage.m_PlayerSubPrograms[3]
        assert not variant.m_KeywordIndices and variant.m_BlobIndex == n+1
        assert stage.m_ParameterBlobIndices[3] == [n]
        assert payload(parts[n+1]) == program
    assert b'_normal' not in parts[2] and b'_CameraOpaqueTexture' in parts[2]
    outputs = signature(vs, b'OSGN')
    for item in signature(ps, b'ISGN'):
        assert any(o[:5] == item[:5] and o[5] & item[5] == item[5] for o in outputs), item


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('game', type=Path)
    root = parser.parse_args().game
    vertex = compile_program(HERE / 'StrandVertex.hlsl', b'vs_5_0')
    pixel = compile_program(HERE / 'StrandD.hlsl', b'ps_5_0')
    output = package(root, make_shader(root, vertex, pixel))
    verify(output, vertex, pixel)
    (HERE / 'StrandD.bundle').write_bytes(output)
    print(f'StrandD.bundle: {len(output)} bytes, embedded shader and bindings verified')

