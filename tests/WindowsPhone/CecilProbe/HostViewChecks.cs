using System;
using System.IO;
using ManagedILInterpreter.LegacyHost;

namespace Wp7CecilProbe
{
    internal static class HostViewChecks
    {
        internal static HostByteView CheckAndViewGuest(byte[] guest)
        {
            var bytes = new byte[] { 0xcc, 0x12, 0x34, 0x56, 0x80, 0xdd };
            var view = new HostByteView(bytes).Slice(1, 4);
            Require(view.Length == 4 && view.ReadInt32LittleEndian(0) == unchecked((int)0x80563412));
            bytes[2] = 0x99;
            Require(view[1] == 0x99 && view.Slice(1, 2)[1] == 0x56);
            Require(view.Slice(view.Length, 0).Length == 0);
            Require(default(HostByteView).ReadEmptyStream());
            Reject(delegate { var ignored = view[-1]; });
            Reject(delegate { var ignored = view[view.Length]; });
            Reject(delegate { view.Slice(3, 2); });
            Reject(delegate { view.Slice(1, int.MaxValue); });
            Reject(delegate { view.ReadInt32LittleEndian(1); });
            Reject(delegate { view.CopyTo(new byte[4], 1); });
            using (var stream = view.OpenRead())
            {
                Require(!stream.CanWrite && stream.Position == 0 && stream.Length == 4);
                Require(stream.ReadByte() == 0x12);
                stream.Seek(0, SeekOrigin.End);
                Require(stream.ReadByte() == -1);
                stream.Position = 1;
                Require(stream.ReadByte() == 0x99);
            }

            // Verify overlap behaves like memmove, not a loop copying forwards.
            view.CopyTo(bytes, 2);
            Require(bytes[2] == 0x12 && bytes[3] == 0x99 && bytes[4] == 0x56 && bytes[5] == 0x80);

            var padded = new byte[guest.Length + 12];
            padded[0] = 0xCC;
            padded[padded.Length - 1] = 0xDD;
            new HostByteView(guest).CopyTo(padded, 5);
            return new HostByteView(padded).Slice(5, guest.Length);
        }

        private static bool ReadEmptyStream(this HostByteView view)
        {
            using (var stream = view.OpenRead()) return stream.Length == 0 && stream.ReadByte() == -1;
        }

        private static void Reject(Action operation)
        {
            try { operation(); }
            catch (ArgumentOutOfRangeException) { return; }
            throw new InvalidOperationException("Out-of-range host byte view operation was accepted.");
        }

        private static void Require(bool condition)
        {
            if (!condition) throw new InvalidOperationException("Host byte view assertion failed.");
        }
    }
}
