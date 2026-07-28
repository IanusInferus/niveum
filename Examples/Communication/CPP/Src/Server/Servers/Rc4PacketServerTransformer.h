#pragma once

#include "IContext.h"

#include "BaseSystem/Cryptography.h"

#include <cstdint>
#include <memory>
#include <mutex>
#include <vector>

namespace Server
{
    class Rc4PacketServerTransformer : public IBinaryTransformer
    {
    private:
        std::mutex LockeeClient;
        std::shared_ptr<Algorithms::RC4> ClientStream;
        bool ClientUseEncryption;

        std::mutex LockeeServer;
        std::shared_ptr<Algorithms::RC4> ServerStream;
        bool ServerUseEncryption;

    public:
        Rc4PacketServerTransformer()
            : ClientUseEncryption(false), ServerUseEncryption(false)
        {
        }

        void SetSecureContext(std::shared_ptr<SecureContext> SecureContext)
        {
            std::unique_lock<std::mutex> LockClient(LockeeClient);
            std::unique_lock<std::mutex> LockServer(LockeeServer);
            ClientUseEncryption = true;
            ServerStream = std::make_shared<Algorithms::RC4>(SecureContext->ServerToken);
            ClientStream = std::make_shared<Algorithms::RC4>(SecureContext->ClientToken);
            ServerStream->Skip(1536);
            ClientStream->Skip(1536);
        }

        void Transform(std::vector<std::uint8_t> &Buffer, int Start, int Count)
        {
            std::unique_lock<std::mutex> Lock(LockeeServer);
            if (!ServerUseEncryption) { return; }

            auto s = ServerStream;
            for (int k = 0; k < Count; k += 1)
            {
                auto Index = Start + k;
                Buffer[Index] = Buffer[Index] ^ s->NextByte();
            }
        }

        void Inverse(std::vector<std::uint8_t> &Buffer, int Start, int Count)
        {
            std::unique_lock<std::mutex> LockClient(LockeeClient);
            if (!ClientUseEncryption) { return; }

            auto s = ClientStream;
            for (int k = 0; k < Count; k += 1)
            {
                auto Index = Start + k;
                Buffer[Index] = Buffer[Index] ^ s->NextByte();
            }

            std::unique_lock<std::mutex> LockServer(LockeeServer);
            if (!ServerUseEncryption) { ServerUseEncryption = true; }
        }
    };
}
