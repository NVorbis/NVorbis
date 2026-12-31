using NVorbis.Contracts;
using System;
using System.Numerics;

namespace NVorbis
{
    class Mapping : IMapping
    {
        IMdct _mdct;
        int[] _couplingAngle;
        int[] _couplingMagnitude;
        IResidue[] _submapResidue;
        int[][] _submapChannels;
        IFloor[] _channelFloor;

        // Per-packet scratch reused across packets (single-threaded decode). All are fully overwritten
        // each DecodePacket before being read, so no reset needed. The last two are per submap and hold
        // only that submap's channels, in channel order.
        IFloorData[] _floorData;
        float[][][] _submapBuffer;
        bool[][] _submapNoExecute;

        public void Init(IPacket packet, int channels, IFloor[] floors, IResidue[] residues, IMdct mdct)
        {
            var submapCount = 1;
            if (packet.ReadBit())
            {
                submapCount += (int)packet.ReadBits(4);
            }

            // square polar mapping
            var couplingSteps = 0;
            if (packet.ReadBit())
            {
                couplingSteps = (int)packet.ReadBits(8) + 1;
            }

            var couplingBits = Utils.ilog(channels - 1);
            _couplingAngle = new int[couplingSteps];
            _couplingMagnitude = new int[couplingSteps];
            for (var j = 0; j < couplingSteps; j++)
            {
                var magnitude = (int)packet.ReadBits(couplingBits);
                var angle = (int)packet.ReadBits(couplingBits);
                if (magnitude == angle || magnitude > channels - 1 || angle > channels - 1)
                {
                    throw new System.IO.InvalidDataException("Invalid magnitude or angle in mapping header!");
                }
                _couplingAngle[j] = angle;
                _couplingMagnitude[j] = magnitude;
            }

            if (0 != packet.ReadBits(2))
            {
                throw new System.IO.InvalidDataException("Reserved bits not 0 in mapping header.");
            }

            var mux = new int[channels];
            if (submapCount > 1)
            {
                for (var c = 0; c < channels; c++)
                {
                    mux[c] = (int)packet.ReadBits(4);
                    if (mux[c] >= submapCount)
                    {
                        throw new System.IO.InvalidDataException("Invalid channel mux submap index in mapping header!");
                    }
                }
            }

            var submapFloor = new IFloor[submapCount];
            _submapResidue = new IResidue[submapCount];
            for (var j = 0; j < submapCount; j++)
            {
                packet.SkipBits(8); // unused placeholder
                var floorNum = (int)packet.ReadBits(8);
                if (floorNum >= floors.Length)
                {
                    throw new System.IO.InvalidDataException("Invalid floor number in mapping header!");
                }
                var residueNum = (int)packet.ReadBits(8);
                if (residueNum >= residues.Length)
                {
                    throw new System.IO.InvalidDataException("Invalid residue number in mapping header!");
                }

                submapFloor[j] = floors[floorNum];
                _submapResidue[j] = residues[residueNum];
            }

            _channelFloor = new IFloor[channels];
            var submapChannelCount = new int[submapCount];
            for (var c = 0; c < channels; c++)
            {
                _channelFloor[c] = submapFloor[mux[c]];
                ++submapChannelCount[mux[c]];
            }

            _submapChannels = new int[submapCount][];
            for (var j = 0; j < submapCount; j++)
            {
                _submapChannels[j] = new int[submapChannelCount[j]];
                var idx = 0;
                for (var c = 0; c < channels; c++)
                {
                    if (mux[c] == j) _submapChannels[j][idx++] = c;
                }
            }

            _mdct = mdct;
        }

        public void DecodePacket(IPacket packet, int blockSize, int channels, float[][] buffer)
        {
            var halfBlockSize = blockSize >> 1;

            // read the noise floor data. Scratch is allocated once and reused across packets.
            if (_floorData == null)
            {
                _floorData = new IFloorData[_channelFloor.Length];
                _submapBuffer = new float[_submapChannels.Length][][];
                _submapNoExecute = new bool[_submapChannels.Length][];
                for (var i = 0; i < _submapChannels.Length; i++)
                {
                    _submapBuffer[i] = new float[_submapChannels[i].Length][];
                    _submapNoExecute[i] = new bool[_submapChannels[i].Length];
                }
            }
            var floorData = _floorData;
            for (var i = 0; i < _channelFloor.Length; i++)
            {
                floorData[i] = _channelFloor[i].Unpack(packet, blockSize, i);

                // pre-clear the residue buffers
                Array.Clear(buffer[i], 0, halfBlockSize);
            }

            // A channel with no encoded energy must still be processed if its coupled partner has energy:
            // the magnitude/angle transform redistributes energy across the pair, so ForceEnergy on both.
            for (var i = 0; i < _couplingAngle.Length; i++)
            {
                if (floorData[_couplingAngle[i]].ExecuteChannel || floorData[_couplingMagnitude[i]].ExecuteChannel)
                {
                    floorData[_couplingAngle[i]].ForceEnergy = true;
                    floorData[_couplingMagnitude[i]].ForceEnergy = true;
                }
            }

            // Decode the submaps into the residue buffer. Each submap's residue covers only the channels muxed
            // to it (spec 4.3.4). The flags are read here, not at floor decode, because the coupling step
            // above can turn a silent channel back on (spec 4.3.3).
            for (var i = 0; i < _submapChannels.Length; i++)
            {
                var submapChannels = _submapChannels[i];
                var submapBuffer = _submapBuffer[i];
                var noExecuteChannel = _submapNoExecute[i];
                for (var j = 0; j < submapChannels.Length; j++)
                {
                    submapBuffer[j] = buffer[submapChannels[j]];
                    noExecuteChannel[j] = !floorData[submapChannels[j]].ExecuteChannel;
                }

                _submapResidue[i].Decode(packet, noExecuteChannel, blockSize, submapBuffer);
            }

            // inverse coupling
            // Reverse order is required: coupling is a chain where later steps can reference channels
            // produced by earlier ones, so it must be undone in the reverse of declaration order.
            // Do NOT change to forward iteration - nothing else in the loop body signals order matters.
            for (var i = _couplingAngle.Length - 1; i >= 0; i--)
            {
                if (floorData[_couplingAngle[i]].ExecuteChannel || floorData[_couplingMagnitude[i]].ExecuteChannel)
                {
                    var magnitude = buffer[_couplingMagnitude[i]];
                    var angle = buffer[_couplingAngle[i]];

                    // we only have to do the first half; MDCT ignores the last half.
                    //
                    // Branchless form of the four-quadrant inverse coupling: with s = (oldM > 0 ? 1 : -1),
                    //   newM = oldM + s * min(oldA, 0)
                    //   newA = oldM - s * max(oldA, 0)
                    // reproduces every quadrant of the original if/else exactly (the min/0 and max/0 splits
                    // mirror the oldA > 0 vs <= 0 test). This makes the loop data-parallel for SIMD.
                    var j = 0;
                    var width = Vector<float>.Count;
                    if (Vector.IsHardwareAccelerated && halfBlockSize >= width)
                    {
                        var zero = Vector<float>.Zero;
                        var one = new Vector<float>(1f);
                        var negOne = new Vector<float>(-1f);
                        var vecLimit = halfBlockSize - halfBlockSize % width;
                        for (; j < vecLimit; j += width)
                        {
                            var oldM = new Vector<float>(magnitude, j);
                            var oldA = new Vector<float>(angle, j);
                            var s = Vector.ConditionalSelect(Vector.GreaterThan(oldM, zero), one, negOne);
                            var newM = oldM + s * Vector.Min(oldA, zero);
                            var newA = oldM - s * Vector.Max(oldA, zero);
                            newM.CopyTo(magnitude, j);
                            newA.CopyTo(angle, j);
                        }
                    }
                    for (; j < halfBlockSize; j++)
                    {
                        float newM, newA;

                        var oldM = magnitude[j];
                        var oldA = angle[j];
                        if (oldM > 0)
                        {
                            if (oldA > 0)
                            {
                                newM = oldM;
                                newA = oldM - oldA;
                            }
                            else
                            {
                                newA = oldM;
                                newM = oldM + oldA;
                            }
                        }
                        else
                        {
                            if (oldA > 0)
                            {
                                newM = oldM;
                                newA = oldM + oldA;
                            }
                            else
                            {
                                newA = oldM;
                                newM = oldM - oldA;
                            }
                        }

                        magnitude[j] = newM;
                        angle[j] = newA;
                    }
                }
            }

            // apply floor / dot product / MDCT (only run if we have sound energy in that channel)
            for (var c = 0; c < _channelFloor.Length; c++)
            {
                if (floorData[c].ExecuteChannel)
                {
                    _channelFloor[c].Apply(floorData[c], blockSize, buffer[c]);
                    _mdct.Reverse(buffer[c], blockSize);
                }
                else
                {
                    // Since we aren't doing the IMDCT, we have to explicitly clear the whole block. The front
                    // half isn't always zero: residue type 2 also writes to the silent channels of its submap.
                    Array.Clear(buffer[c], 0, blockSize);
                }
            }
        }
    }
}
