using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Algorithms;

namespace Server
{
    public class Rc4PacketServerTransformer : IBinaryTransformer
    {
        private Object lockeeClientt = new Object();
        private RC4 ClientStream;
        private Boolean ClientUseEncryption = false;

        private Object lockeeServer = new Object();
        private RC4 ServerStream;
        private Boolean ServerUseEncryption = false;

        public void SetSecureContext(SecureContext SecureContext)
        {
            lock (lockeeClientt)
            lock (lockeeServer)
            {
                ClientUseEncryption = true;
                ServerStream = new RC4(SecureContext.ServerToken);
                ClientStream = new RC4(SecureContext.ClientToken);
                ServerStream.Skip(1536);
                ClientStream.Skip(1536);
            }
        }

        public void Transform(Byte[] Buffer, int Start, int Count)
        {
            lock (lockeeServer)
            {
                if (!ServerUseEncryption) { return; }

                var s = ServerStream;
                for (int k = 0; k < Count; k += 1)
                {
                    var Index = Start + k;
                    Buffer[Index] = (Byte)(Buffer[Index] ^ s.NextByte());
                }
            }
        }

        public void Inverse(Byte[] Buffer, int Start, int Count)
        {
            lock (lockeeClientt)
            {
                if (!ClientUseEncryption) { return; }

                var s = ClientStream;
                for (int k = 0; k < Count; k += 1)
                {
                    var Index = Start + k;
                    Buffer[Index] = (Byte)(Buffer[Index] ^ s.NextByte());
                }

                lock (lockeeServer)
                {
                    if (!ServerUseEncryption) { ServerUseEncryption = true; }
                }
            }
        }
    }
}
