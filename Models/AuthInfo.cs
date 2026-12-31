using System;
using System.Text.Json.Serialization;

namespace SoobooFences.Models
{
    public enum ProStatus
    {
        NotActive,
        Active,
        Expired,
        /// <summary>本次会话尚未从服务端成功获取过 PRO 数据（断网/刷新未完成），按非 PRO 处理</summary>
        Unknown
    }

    public class AuthSection
    {
        public string? Token { get; set; }
        public string? Email { get; set; }
    }

    public class UserInfoData
    {
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public long Id { get; set; }
        public string? Email { get; set; }
        public string? ProExpireTime { get; set; }
        /// <summary>服务端当前时间：PRO 过期判断直接以它为"当前时间"基准，不依赖本机时钟</summary>
        public string? ServerTime { get; set; }
        public string? CreateTime { get; set; }
    }

    public class ApiResponse<T>
    {
        public bool Success { get; set; }
        public int Code { get; set; }
        public string? Msg { get; set; }
        public T? Data { get; set; }
    }

    public static class ProStatusHelper
    {
        public static ProStatus Resolve(string? proExpireTime)
            => Resolve(proExpireTime, DateTime.Now);

        /// <summary>nowLocal：判定"当前时间"的基准（服务端下发的 serverTime），
        /// 防止用户改本机时间导致过期判断失真</summary>
        public static ProStatus Resolve(string? proExpireTime, DateTime nowLocal)
        {
            if (string.IsNullOrWhiteSpace(proExpireTime))
                return ProStatus.NotActive;
            if (!DateTime.TryParse(proExpireTime, out var t))
                return ProStatus.NotActive;
            if (t.Year == 2099)
                return ProStatus.Active;
            return t > nowLocal ? ProStatus.Active : ProStatus.Expired;
        }

        public static string DisplayStatus(ProStatus s) => s switch
        {
            ProStatus.Active => "已开通",
            ProStatus.Expired => "已过期",
            ProStatus.Unknown => "获取失败",
            _ => "未开通"
        };

        public static string DisplayExpireTime(string? proExpireTime)
        {
            if (string.IsNullOrWhiteSpace(proExpireTime)) return "";
            if (!DateTime.TryParse(proExpireTime, out var t)) return proExpireTime;
            if (t.Year == 2099) return "永久";
            return t.ToString("yyyy-MM-dd");
        }

        public static bool IsPermanent(string? proExpireTime)
        {
            if (string.IsNullOrWhiteSpace(proExpireTime)) return false;
            if (!DateTime.TryParse(proExpireTime, out var t)) return false;
            return t.Year == 2099;
        }
    }
}
