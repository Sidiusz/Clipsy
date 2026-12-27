Texture2D<float4> previous : register(t0);
Texture2D<float4> current : register(t1);
RWTexture2D<uint> changes : register(u0);
groupshared uint changed;
groupshared uint slot;

// Вне границ обе текстуры возвращают нули. Альфа рабочего стола у Clipsy всегда 255.
[numthreads(16, 16, 1)]
void CompareTiles(uint3 position : SV_DispatchThreadID, uint3 group : SV_GroupID, uint index : SV_GroupIndex)
{
    if (index == 0) changed = 0;
    GroupMemoryBarrierWithGroupSync();
    float3 rgb = current.Load(int3(position.xy, 0)).rgb;
    if (any(previous.Load(int3(position.xy, 0)).rgb != rgb))
        InterlockedOr(changed, 1);
    GroupMemoryBarrierWithGroupSync();
    // Первая строка хранит счётчик. Координаты и пиксели всех изменённых
    // блоков забираем за одну синхронизацию GPU и CPU.
    if (index == 0) {
        slot = 0;
        if (changed) {
            uint old;
            InterlockedAdd(changes[uint2(0,0)], 1, old);
            uint w, h;
            changes.GetDimensions(w, h);
            if (old + 1 < h) {
                slot = old + 1;
                changes[uint2(0, slot)] = group.x | (group.y << 16);
            }
        }
    }
    GroupMemoryBarrierWithGroupSync();
    if (slot) {
        uint3 c = (uint3)round(rgb * 255);
        changes[uint2(index + 1, slot)] = (c.r << 16) | (c.g << 8) | c.b | 0xff000000;
    }
}
