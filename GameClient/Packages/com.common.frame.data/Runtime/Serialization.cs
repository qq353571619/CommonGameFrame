#nullable enable

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace Frame.Data
{
    public interface IJsonSerializer
    {
        string Serialize<T>(T value);
        T Deserialize<T>(string json);
    }

    public interface ISaveCrypto
    {
        byte[] Protect(byte[] plaintext);
        byte[] Unprotect(byte[] protectedData);
    }

    public interface IAuthenticatedSaveCrypto : ISaveCrypto
    {
        byte[] Protect(byte[] plaintext, string slot, int schemaVersion);
        byte[] Unprotect(byte[] protectedData, string slot, int schemaVersion);
    }

    public sealed class AesCbcHmacSaveCrypto : IAuthenticatedSaveCrypto, IDisposable
    {
        public const byte FormatVersion = 1;
        public const int IvSize = 16;
        public const int TagSize = 32;

        private const int HeaderSize = 1 + IvSize;
        private readonly object _gate = new();
        private readonly byte[] _encryptionKey;
        private readonly byte[] _authenticationKey;
        private bool _disposed;

        public AesCbcHmacSaveCrypto(byte[] key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));
            if (key.Length != 32)
                throw new ArgumentException("An AES-CBC/HMAC key must be 32 bytes long.", nameof(key));

            var masterKey = (byte[])key.Clone();
            try
            {
                using var derivation = new HMACSHA256(masterKey);
                _encryptionKey = derivation.ComputeHash(new[] { (byte)0x01 });
                _authenticationKey = derivation.ComputeHash(new[] { (byte)0x02 });
            }
            finally
            {
                Array.Clear(masterKey, 0, masterKey.Length);
            }
        }

        public byte[] Protect(byte[] plaintext) => ProtectCore(plaintext, string.Empty, 0);

        public byte[] Unprotect(byte[] protectedData) => UnprotectCore(protectedData, string.Empty, 0);

        public byte[] Protect(byte[] plaintext, string slot, int schemaVersion)
        {
            ValidateContext(slot, schemaVersion);
            return ProtectCore(plaintext, slot, schemaVersion);
        }

        public byte[] Unprotect(byte[] protectedData, string slot, int schemaVersion)
        {
            if (string.IsNullOrEmpty(slot) || schemaVersion <= 0)
                throw new CryptographicException("The authenticated save context is invalid.");
            return UnprotectCore(protectedData, slot, schemaVersion);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                    return;
                _disposed = true;
                Array.Clear(_encryptionKey, 0, _encryptionKey.Length);
                Array.Clear(_authenticationKey, 0, _authenticationKey.Length);
            }
        }

        private byte[] ProtectCore(byte[] plaintext, string slot, int schemaVersion)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (plaintext == null)
                    throw new ArgumentNullException(nameof(plaintext));

                var iv = new byte[IvSize];
                RandomNumberGenerator.Fill(iv);
                byte[] ciphertext;
                using (var aes = Aes.Create())
                {
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = _encryptionKey;
                    aes.IV = iv;
                    using var encryptor = aes.CreateEncryptor();
                    ciphertext = encryptor.TransformFinalBlock(plaintext, 0, plaintext.Length);
                }

                var authenticatedLength = HeaderSize + ciphertext.Length;
                var result = new byte[authenticatedLength + TagSize];
                result[0] = FormatVersion;
                Buffer.BlockCopy(iv, 0, result, 1, iv.Length);
                Buffer.BlockCopy(ciphertext, 0, result, HeaderSize, ciphertext.Length);
                var tag = ComputeTag(result, authenticatedLength, BuildAssociatedData(slot, schemaVersion));
                Buffer.BlockCopy(tag, 0, result, authenticatedLength, tag.Length);
                return result;
            }
        }

        private byte[] UnprotectCore(byte[] protectedData, string slot, int schemaVersion)
        {
            lock (_gate)
            {
                ThrowIfDisposed();
                if (protectedData == null)
                    throw new ArgumentNullException(nameof(protectedData));
                if (protectedData.Length < HeaderSize + TagSize || protectedData[0] != FormatVersion)
                    throw new CryptographicException("The authenticated save payload is invalid.");

                var authenticatedLength = protectedData.Length - TagSize;
                var expectedTag = ComputeTag(protectedData, authenticatedLength, BuildAssociatedData(slot, schemaVersion));
                if (!FixedTimeEquals(expectedTag, protectedData, authenticatedLength))
                    throw new CryptographicException("The authenticated save payload failed its integrity check.");

                var iv = new byte[IvSize];
                Buffer.BlockCopy(protectedData, 1, iv, 0, iv.Length);
                using var aes = Aes.Create();
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = _encryptionKey;
                aes.IV = iv;
                using var decryptor = aes.CreateDecryptor();
                return decryptor.TransformFinalBlock(protectedData, HeaderSize, authenticatedLength - HeaderSize);
            }
        }

        private byte[] ComputeTag(byte[] data, int authenticatedLength, byte[] associatedData)
        {
            using var stream = new MemoryStream(checked(authenticatedLength + sizeof(int) + associatedData.Length));
            stream.Write(data, 0, authenticatedLength);
            stream.WriteByte((byte)(associatedData.Length >> 24));
            stream.WriteByte((byte)(associatedData.Length >> 16));
            stream.WriteByte((byte)(associatedData.Length >> 8));
            stream.WriteByte((byte)associatedData.Length);
            stream.Write(associatedData, 0, associatedData.Length);
            stream.Position = 0;
            using var hmac = new HMACSHA256(_authenticationKey);
            return hmac.ComputeHash(stream);
        }

        private static bool FixedTimeEquals(byte[] expected, byte[] actual, int actualOffset)
        {
            var difference = 0;
            for (var index = 0; index < expected.Length; index++)
                difference |= expected[index] ^ actual[actualOffset + index];
            return difference == 0;
        }

        private static void ValidateContext(string slot, int schemaVersion)
        {
            if (string.IsNullOrEmpty(slot))
                throw new ArgumentException("A save slot is required for authenticated encryption.", nameof(slot));
            if (schemaVersion <= 0)
                throw new ArgumentOutOfRangeException(nameof(schemaVersion));
        }

        private static byte[] BuildAssociatedData(string slot, int schemaVersion)
            => Encoding.UTF8.GetBytes("Frame.Data.AesCbcHmac.v1|" + slot + "|" + schemaVersion);

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(AesCbcHmacSaveCrypto));
        }
    }

    public sealed class JsonUtilitySerializer : IJsonSerializer
    {
        public string Serialize<T>(T value)
        {
            if (value is null)
                throw new ArgumentNullException(nameof(value));
            return UnityEngine.JsonUtility.ToJson(value);
        }

        public T Deserialize<T>(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new ArgumentNullException(nameof(json));
            return UnityEngine.JsonUtility.FromJson<T>(json);
        }
    }
}
