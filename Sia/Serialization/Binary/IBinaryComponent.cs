using System.Buffers;

namespace Sia.Serialization.Binary;

internal interface IImportAnchor;

public interface IBinaryComponent
{
    bool Write<TWriter>(ref MemoryPackComponentSerializer codec, ref TWriter writer, Entity entity)
        where TWriter : IBufferWriter<byte>;

    bool Read(ref MemoryPackComponentSerializer codec, ref ReadOnlySequence<byte> buffer,
        Dictionary<EntityId, Entity> entityMap);
}
