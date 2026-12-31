using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoobooFences.Models;

namespace SoobooFences.Services
{
    /// <summary>
    /// 认证信息（Token/Email）独立存储：auth.dat = DPAPI(CurrentUser) 加密的 Base64(JSON)。
    /// 与 settings.json 分离——配置文件可自由分享/编辑而无凭证泄漏；
    /// 文件被拷贝到其他机器或其他 Windows 用户下无法解密（解密失败视为未登录）。
    /// 注意：同机同用户进程仍可解密，DPAPI 防搬运不防同机篡改。
    /// token 为空但 email 存在时保留 email（用于登录窗口回填上次登录账号）；
    /// 两者都为空才删除文件。
    /// </summary>
    internal static class AuthStore
    {
        /// <summary>应用专属附加熵：防止同用户下其他程序的数据被移花接木</summary>
        private static readonly byte[] _entropy = "SoobooFences.Auth.v1"u8.ToArray();

        private static readonly JsonSerializerOptions _jsonOpts = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        /// <summary>加载认证信息；文件不存在/解密失败/损坏一律返回 (null, null) 并清掉坏文件（视为未登录）</summary>
        public static (string? Token, string? Email) Load(string path)
        {
            try
            {
                if (!File.Exists(path)) return (null, null);
                var cipher = Convert.FromBase64String(File.ReadAllText(path).Trim());
                var plain = ProtectedData.Unprotect(cipher, _entropy, DataProtectionScope.CurrentUser);
                var auth = JsonSerializer.Deserialize<AuthSection>(plain, _jsonOpts);
                return (auth?.Token, auth?.Email);
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"AuthStore load failed (treated as logged out): {ex.Message}");
                try { File.Delete(path); } catch { }
                return (null, null);
            }
        }

        /// <summary>保存认证信息；token 与 email 均为空时等价于删除（仅 email 时保留用于回填上次登录账号）</summary>
        public static void Save(string path, string? token, string? email)
        {
            try
            {
                if (string.IsNullOrEmpty(token) && string.IsNullOrEmpty(email)) { Delete(path); return; }
                var json = JsonSerializer.Serialize(new AuthSection { Token = token, Email = email }, _jsonOpts);
                var cipher = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), _entropy, DataProtectionScope.CurrentUser);
                File.WriteAllText(path, Convert.ToBase64String(cipher));
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"AuthStore save failed: {ex.Message}");
            }
        }

        public static void Delete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Helpers.Trace.Dbg($"AuthStore delete failed: {ex.Message}"); }
        }
    }
}
