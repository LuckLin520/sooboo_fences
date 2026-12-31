using System;
using System.Security.Cryptography;
using System.Text;

namespace SoobooFences.Services
{
    public static class CryptoService
    {
        // AES 块长与 IV 长度（CryptoJS IV_LEN=16）；密文长度必须是 16 的整数倍
        private const int IvLen = 16;

        /// <summary>AES 密钥原文为 8 随机字节的十六进制串（16 个 ASCII 字符 → 16 字节密钥）</summary>
        public static (string keyStr, byte[] keyBytes) GenerateAESKey()
        {
            var raw = new byte[8];
            RandomNumberGenerator.Fill(raw);
            var keyStr = Convert.ToHexString(raw).ToLowerInvariant();
            return (keyStr, Encoding.UTF8.GetBytes(keyStr));
        }

        public static string? EncryptRSA(string keyStr)
        {
            try
            {
                var pem = $"-----BEGIN PUBLIC KEY-----\n{AppConfig.ServerPublicKeyBase64}\n-----END PUBLIC KEY-----";
                using var rsa = RSA.Create();
                rsa.ImportFromPem(pem);
                var data = Encoding.UTF8.GetBytes(keyStr);
                var encrypted = rsa.Encrypt(data, RSAEncryptionPadding.Pkcs1);
                return Convert.ToBase64String(encrypted);
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"EncryptRSA failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>请求体信封：Base64(IV(16) || RSA(AES密钥) || AES密文)，密钥随体下发，无需额外请求头</summary>
        public static (byte[] keyBytes, string payload) EncryptPayload(string plainText)
        {
            var (keyStr, keyBytes) = GenerateAESKey();
            var rsaKey = EncryptRSA(keyStr) ?? throw new InvalidOperationException("RSA 加密 AES 密钥失败");
            var keyBlock = Convert.FromBase64String(rsaKey);
            var iv = RandomNumberGenerator.GetBytes(IvLen);
            var cipherBytes = EncryptCore(plainText, keyBytes, iv);

            var buf = new byte[IvLen + keyBlock.Length + cipherBytes.Length];
            var offset = 0;
            Buffer.BlockCopy(iv, 0, buf, offset, IvLen);
            offset += IvLen;
            Buffer.BlockCopy(keyBlock, 0, buf, offset, keyBlock.Length);
            offset += keyBlock.Length;
            Buffer.BlockCopy(cipherBytes, 0, buf, offset, cipherBytes.Length);
            return (keyBytes, Convert.ToBase64String(buf));
        }

        /// <summary>Base64(IV(16) || AES密文)</summary>
        public static string EncryptAES(string plainText, byte[] keyBytes)
        {
            var iv = RandomNumberGenerator.GetBytes(IvLen);
            var cipherBytes = EncryptCore(plainText, keyBytes, iv);

            var buf = new byte[IvLen + cipherBytes.Length];
            Buffer.BlockCopy(iv, 0, buf, 0, IvLen);
            Buffer.BlockCopy(cipherBytes, 0, buf, IvLen, cipherBytes.Length);
            return Convert.ToBase64String(buf);
        }

        public static string? DecryptAES(string base64Data, byte[] keyBytes)
        {
            try
            {
                if (string.IsNullOrEmpty(base64Data)) return null;
                var buf = Convert.FromBase64String(base64Data);
                if (buf.Length <= IvLen || (buf.Length - IvLen) % 16 != 0)
                {
                    Helpers.Trace.Dbg($"DecryptAES bad length: {buf.Length}");
                    return null;
                }

                var iv = new byte[IvLen];
                Buffer.BlockCopy(buf, 0, iv, 0, IvLen);

                using var aes = Aes.Create();
                aes.Key = keyBytes;
                aes.IV = iv;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;

                using var decryptor = aes.CreateDecryptor();
                var plainBytes = decryptor.TransformFinalBlock(buf, IvLen, buf.Length - IvLen);
                return Encoding.UTF8.GetString(plainBytes);
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"DecryptAES failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>AES/CBC/PKCS7 加密，IV 由调用方决定（信封与裸密文的 IV 位置不同）</summary>
        private static byte[] EncryptCore(string plainText, byte[] keyBytes, byte[] iv)
        {
            using var aes = Aes.Create();
            aes.Key = keyBytes;
            aes.IV = iv;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.PKCS7;

            var plainBytes = Encoding.UTF8.GetBytes(plainText);
            using var encryptor = aes.CreateEncryptor();
            return encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
        }
    }
}
