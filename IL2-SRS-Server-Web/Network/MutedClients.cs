using System;
using System.Collections.Generic;
using System.Net;

namespace Ciribob.IL2.SimpleRadio.Standalone.Server.Network
{
    /// <summary>
    /// The clients an admin muted, kept apart from the connected clients so that a mute outlasts the connection:
    /// a client that reconnects is still muted. A client is the same one when it has the same guid, or, as the
    /// SRS client makes a new guid each time it starts, the same name from the same address. Kept until the
    /// client is unmuted or the server process ends.
    /// </summary>
    internal sealed class MutedClients
    {
        internal const int Limit = 1000;

        private readonly object _lock = new object();
        private readonly List<(string Guid, IPAddress Address, string Name)> _muted =
            new List<(string Guid, IPAddress Address, string Name)>();

        public void Mute(string guid, IPAddress address, string name)
        {
            lock (_lock)
            {
                _muted.RemoveAll(muted => Matches(muted, guid, address, name));
                if (_muted.Count >= Limit)
                {
                    _muted.RemoveAt(0);
                }

                _muted.Add((guid, address, name));
            }
        }

        public void Unmute(string guid, IPAddress address, string name)
        {
            lock (_lock)
            {
                _muted.RemoveAll(muted => Matches(muted, guid, address, name));
            }
        }

        public bool IsMuted(string guid, IPAddress address, string name)
        {
            lock (_lock)
            {
                return _muted.Exists(muted => Matches(muted, guid, address, name));
            }
        }

        private static bool Matches((string Guid, IPAddress Address, string Name) muted, string guid,
            IPAddress address, string name)
        {
            return string.Equals(muted.Guid, guid, StringComparison.Ordinal) ||
                   (address != null && address.Equals(muted.Address) && !string.IsNullOrWhiteSpace(name) &&
                    string.Equals(muted.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }
}
