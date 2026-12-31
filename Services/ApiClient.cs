using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SoobooFences.Services
{
    public static class ApiClient
    {
        private static readonly HttpClient _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        private static readonly JsonSerializerOptions _jsonOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        private static string BaseUrl => AppConfig.ApiBaseUrl.TrimEnd('/');

        private static string? ExtractToken(HttpResponseMessage resp)
        {
            if (resp.Headers.TryGetValues("Authorization", out var vals))
            {
                foreach (var v in vals)
                {
                    if (v.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                        return v.Substring(7).Trim();
                    return v.Trim();
                }
            }
            return null;
        }

        private static async Task<(string? body, string? token, bool isEncrypted)> SendAsync(
            HttpMethod method, string path, object? bodyObj, string? token, bool forceNoEncry = false)
        {
            var encry = AppConfig.IsEncryEnabled && !forceNoEncry;
            byte[]? aesKeyBytes = null;
            // 服务端从请求体的信封里取 AES 密钥（IV 后紧跟 RSA 块），无业务参数的请求也必须带一个信封，
            // 否则服务端拿不到 key、加密响应时直接 500（userInfo/logout/sendCode 曾因此全挂）
            var json = bodyObj != null ? JsonSerializer.Serialize(bodyObj, _jsonOpts) : (encry ? "{}" : null);

            var url = BaseUrl + path;
            var req = new HttpRequestMessage(method, url);

            if (!string.IsNullOrEmpty(token))
                req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);

            if (json != null)
            {
                string payload;
                if (encry)
                {
                    // 密钥随信封（IV ‖ RSA(key) ‖ 密文）下发，不再走 X-Ysk 头
                    var env = CryptoService.EncryptPayload(json);
                    aesKeyBytes = env.keyBytes;
                    payload = env.payload;
                }
                else
                {
                    payload = json;
                }

                req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
                if (encry)
                    req.Headers.Accept.Clear();
            }

            Helpers.Trace.Dbg($"ApiClient {method} {url} encry={encry}");

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req);
            }
            // .NET 把 HttpClient.Timeout 超时也报成 TaskCanceledException（内层 TimeoutException）；
            // 本方法不传外部 CancellationToken，所以走到这里只可能是超时
            catch (TaskCanceledException)
            {
                Helpers.Trace.Dbg($"ApiClient timeout: {method} {path}");
                throw new Exception("请求超时，请检查网络后重试");
            }
            // HttpRequestException 的 Message 是英文原文（DNS/连接/TLS/代理），只进日志，不展示给用户
            catch (HttpRequestException ex)
            {
                Helpers.Trace.Dbg($"ApiClient network error: {ex.Message}");
                throw new Exception("网络连接失败，请检查网络后重试");
            }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"ApiClient request error: {ex.Message}");
                throw new Exception("请求失败，请稍后重试");
            }

            var respToken = ExtractToken(resp);
            var rawBody = await resp.Content.ReadAsStringAsync();

            string? plainBody = rawBody;
            if (encry && aesKeyBytes != null)
            {
                // 解密失败（如服务端本就返回明文）保留原始响应体；引号与空白同服务端 normalize 一并容忍
                var decrypted = CryptoService.DecryptAES(rawBody.Trim().Trim('"', '\''), aesKeyBytes);
                if (decrypted != null)
                    plainBody = decrypted;
            }

            Helpers.Trace.Dbg($"ApiClient resp {(int)resp.StatusCode} body={plainBody?.Substring(0, Math.Min(500, plainBody.Length))}");

            if ((int)resp.StatusCode == 401)
                throw new ApiException(401, "未登录或登录已过期", plainBody);
            // HTTP 层失败（如路径错误 404）直接报错：Spring 错误体没有 code 字段，
            // 按 ApiResponse 解析会得到 Code=0 被误判为成功，导致"登录成功但未返回 token"这类误导提示
            if ((int)resp.StatusCode >= 400)
                throw new ApiException((int)resp.StatusCode, $"服务器错误({(int)resp.StatusCode})", plainBody);

            return (plainBody, respToken, encry);
        }

        public static async Task SendCodeAsync(string email)
        {
            // sendCode 用 ?email= 传参，信封仍随空 body（{}）下发，服务端才有 key 加密响应
            var path = $"/sooboo/fencesAuth/sendCode?email={Uri.EscapeDataString(email)}";
            var (respBody, _, _) = await SendAsync(HttpMethod.Post, path, null, null);
            if (string.IsNullOrEmpty(respBody))
                return;
            try
            {
                var api = JsonSerializer.Deserialize<Models.ApiResponse<object>>(respBody, _jsonOpts);
                if (api != null && api.Code != 200 && api.Code != 0)
                    throw new Exception(api.Msg ?? $"发送失败({api.Code})");
            }
            catch (Exception ex) when (ex is ApiException) { throw; }
            catch { /* 非标准响应视为成功 */ }
        }

        public static async Task<string?> RegistAsync(string email, string password, string emailCode)
        {
            var body = new RegistRequestBody { Email = email, Password = password, EmailCode = emailCode };
            var (respBody, token, _) = await SendAsync(HttpMethod.Post, "/sooboo/fencesAuth/regist", body, null);
            EnsureSuccess(respBody);
            return token;
        }

        public static async Task<string?> LoginAsync(string email, string password)
        {
            var body = new LoginRequestBody { Email = email, Password = password };
            var (respBody, token, _) = await SendAsync(HttpMethod.Post, "/sooboo/fencesAuth/login", body, null);
            EnsureSuccess(respBody);
            return token;
        }

        public static async Task<Models.UserInfoData?> GetUserInfoAsync(string token)
        {
            var (respBody, _, _) = await SendAsync(HttpMethod.Post, "/sooboo/fencesAuth/userInfo", null, token);
            if (string.IsNullOrEmpty(respBody)) return null;
            try
            {
                var api = JsonSerializer.Deserialize<Models.ApiResponse<Models.UserInfoData>>(respBody, _jsonOpts);
                if (api == null) throw new Exception("解析用户信息失败");
                if (api.Code == 2001 || api.Code == 2002)
                    throw new ApiException(api.Code, api.Msg ?? "登录已过期", respBody);
                if (api.Code != 200 && api.Code != 0)
                    throw new ApiException(api.Code, api.Msg ?? $"获取用户信息失败({api.Code})", respBody);
                return api.Data;
            }
            catch (ApiException) { throw; }
            catch (Exception ex)
            {
                Helpers.Trace.Dbg($"GetUserInfo parse failed: {ex.Message} body={respBody}");
                throw new Exception($"解析用户信息失败: {ex.Message}");
            }
        }

        public static async Task LogoutAsync(string token)
        {
            var (respBody, _, _) = await SendAsync(HttpMethod.Post, "/sooboo/fencesAuth/logout", null, token);
            // logout success: {success:true,code:200,data:null}
            if (!string.IsNullOrEmpty(respBody))
            {
                try
                {
                    var api = JsonSerializer.Deserialize<Models.ApiResponse<object>>(respBody, _jsonOpts);
                    if (api != null && api.Code != 200 && api.Code != 0)
                        throw new ApiException(api.Code, api.Msg ?? $"退出失败({api.Code})", respBody);
                }
                catch (ApiException) { throw; }
                catch { }
            }
        }

        private static void EnsureSuccess(string? body)
        {
            if (string.IsNullOrEmpty(body)) return;
            try
            {
                var api = JsonSerializer.Deserialize<Models.ApiResponse<object>>(body, _jsonOpts);
                if (api == null) return;
                if (api.Code == 2001 || api.Code == 2002)
                    throw new ApiException(api.Code, api.Msg ?? "登录已过期", body);
                if (api.Code != 200 && api.Code != 0)
                    throw new ApiException(api.Code, api.Msg ?? $"请求失败({api.Code})", body);
            }
            catch (ApiException) { throw; }
            catch { }
        }

        private static string? ParseMsg(string body)
        {
            try
            {
                var api = JsonSerializer.Deserialize<Models.ApiResponse<object>>(body, _jsonOpts);
                return api?.Msg;
            }
            catch { return null; }
        }
    }

    /// <summary>登录请求体。必须是具名公共类：匿名类型是私有不可变类型，
    /// Obfuscar(HidePrivateApi) 混淆会重命名类型并抹掉构造器参数名，
    /// System.Text.Json 反射序列化会抛 "deserialization constructor ... null names"。
    /// 公共成员被 KeepPublicApi=true 保留；JSON 键由 CamelCase 命名策略转为小写。</summary>
    public class LoginRequestBody
    {
        public string Email { get; set; } = "";
        public string Password { get; set; } = "";
    }

    public class RegistRequestBody : LoginRequestBody
    {
        public string EmailCode { get; set; } = "";
    }

    public class ApiException : Exception
    {
        public int Code { get; }
        public string? RawBody { get; }
        public ApiException(int code, string msg, string? rawBody = null) : base(msg)
        {
            Code = code;
            RawBody = rawBody;
        }
    }
}
