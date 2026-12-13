// <copyright file="AckItem.cs" company="MUnique">
// Vendored from the kcp2k project (https://github.com/MirrorNetworking/kcp2k),
// licensed under the MIT license. See LICENSE in this directory.
// </copyright>

#nullable disable
namespace MUnique.OpenMU.Network.Kcp
{
    internal struct AckItem
    {
        internal uint serialNumber;
        internal uint timestamp;
    }
}
