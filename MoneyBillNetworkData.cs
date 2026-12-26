using System;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// Compact, deterministic bill state replicated by the Host.
/// Visual movement is reconstructed locally from these parameters.
/// </summary>
[Serializable]
public struct MoneyBillNetworkData : INetworkSerializable, IEquatable<MoneyBillNetworkData>
{
    public uint id;
    public byte denominationIndex; // 0=$1, 1=$2, 2=$5, 3=$10, 4=$20.
    public Vector3 startPosition;
    public Vector3 endPosition;
    public double startServerTime;
    public float duration;
    public float startYaw;
    public float endYaw;
    public uint seed;
    public bool isScatterFlight;
    public bool hasScattered;

    public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
    {
        serializer.SerializeValue(ref id);
        serializer.SerializeValue(ref denominationIndex);
        serializer.SerializeValue(ref startPosition);
        serializer.SerializeValue(ref endPosition);
        serializer.SerializeValue(ref startServerTime);
        serializer.SerializeValue(ref duration);
        serializer.SerializeValue(ref startYaw);
        serializer.SerializeValue(ref endYaw);
        serializer.SerializeValue(ref seed);
        serializer.SerializeValue(ref isScatterFlight);
        serializer.SerializeValue(ref hasScattered);
    }

    public bool Equals(MoneyBillNetworkData other)
    {
        return id == other.id
            && denominationIndex == other.denominationIndex
            && startPosition == other.startPosition
            && endPosition == other.endPosition
            && startServerTime.Equals(other.startServerTime)
            && duration.Equals(other.duration)
            && startYaw.Equals(other.startYaw)
            && endYaw.Equals(other.endYaw)
            && seed == other.seed
            && isScatterFlight == other.isScatterFlight
            && hasScattered == other.hasScattered;
    }

    public override bool Equals(object obj)
    {
        return obj is MoneyBillNetworkData other && Equals(other);
    }

    public override int GetHashCode()
    {
        unchecked
        {
            int hash = (int)id;
            hash = (hash * 397) ^ denominationIndex;
            hash = (hash * 397) ^ startPosition.GetHashCode();
            hash = (hash * 397) ^ endPosition.GetHashCode();
            hash = (hash * 397) ^ startServerTime.GetHashCode();
            hash = (hash * 397) ^ duration.GetHashCode();
            hash = (hash * 397) ^ startYaw.GetHashCode();
            hash = (hash * 397) ^ endYaw.GetHashCode();
            hash = (hash * 397) ^ (int)seed;
            hash = (hash * 397) ^ (isScatterFlight ? 1 : 0);
            hash = (hash * 397) ^ (hasScattered ? 1 : 0);
            return hash;
        }
    }
}
