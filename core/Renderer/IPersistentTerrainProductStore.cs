namespace LunarRay.Core.Renderer;

/// <summary>Optional bounded off-thread persistent product store used by terrain render work.</summary>
internal interface IPersistentTerrainProductStore
{
    bool TryGet(byte[] key, out Task<byte[]?> result);
    bool TryPut(byte[] key, byte[] value, out Task<bool> result);
}