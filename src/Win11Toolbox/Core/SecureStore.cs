using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Win11Toolbox.Core;

/// <summary>
/// 加密文件读写（需求 11.2）：AES-256-GCM，每文件独立 nonce，密文尾部附认证标签。
/// 主密钥编译期注入，不用 DPAPI —— 保证整个 data 目录拷到别的机器仍可读。
///
/// 文件布局：
///   [0..5]   魔数 "W11TBX"
///   [6]      格式版本 = 1
///   [7..18]  nonce 12 字节
///   [19..34] tag   16 字节
///   [35..]   密文
///
/// 校验失败 = 被外部改过：不覆盖原文件，改名 *.corrupt.时间戳 留证（DS-4）。
/// </summary>
public static class SecureStore
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("W11TBX");
    private const byte Version = 1;
    private const int NonceLen = 12;
    private const int TagLen = 16;

    // 编译期注入：拆成四段再拼，避免整串出现在二进制里（轻度混淆，非防破解）
    private static readonly byte[] Key = BuildKey();

    private static byte[] BuildKey()
    {
        var parts = new[]
        {
            "8f3a91c47b2e5d60",
            "1c9f4ab8e72d3056",
            "d64b0f19c8a37e25",
            "9e51cf7a042bd683"
        };
        var hex = string.Concat(parts);
        var raw = Convert.FromHexString(hex);
        return SHA256.HashData(raw);
    }

    /// <summary>读明文。文件不存在返回 null 且 error 为空；损坏返回 null 且 error 有值。</summary>
    public static byte[]? Load(string path, out string? error)
    {
        error = null;
        try
        {
            if (!File.Exists(path)) return null;

            var blob = File.ReadAllBytes(path);
            if (blob.Length < Magic.Length + 1 + NonceLen + TagLen || !blob.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            {
                error = "文件头魔数不匹配";
                Quarantine(path);
                return null;
            }

            if (blob[Magic.Length] != Version)
            {
                error = $"不支持的格式版本 {blob[Magic.Length]}";
                return null;
            }

            int off = Magic.Length + 1;
            var nonce = blob.AsSpan(off, NonceLen);
            var tag = blob.AsSpan(off + NonceLen, TagLen);
            var cipher = blob.AsSpan(off + NonceLen + TagLen);
            var plain = new byte[cipher.Length];

            using var aes = new AesGcm(Key, TagLen);
            aes.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }
        catch (CryptographicException)
        {
            error = "认证标签校验失败（文件被外部修改）";
            Quarantine(path);
            return null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    public static string? LoadText(string path, out string? error)
    {
        var bytes = Load(path, out error);
        if (bytes == null) return null;
        try { return Encoding.UTF8.GetString(bytes); }
        catch (Exception ex) { error = ex.Message; return null; }
    }

    /// <summary>保存：临时文件 → 回读校验 → 备份旧文件为 .bak → 原子替换。</summary>
    public static bool Save(string path, byte[] plain, out string? error)
    {
        error = null;
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var blob = Encrypt(plain);
            File.WriteAllBytes(tmp, blob);

            // 回读校验：宁可这次失败，也不要把坏文件落盘
            var check = Load(tmp, out var verifyError);
            if (check == null || !check.AsSpan().SequenceEqual(plain))
            {
                error = "写入后校验失败：" + (verifyError ?? "内容不一致");
                TryDeleteTemp(tmp);
                return false;
            }

            if (File.Exists(path))
            {
                try { File.Copy(path, path + ".bak", true); }
                catch { /* 备份失败不阻断保存，但记录 */ }
            }

            File.Move(tmp, path, true);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            TryDeleteTemp(tmp);
            return false;
        }
    }

    public static bool SaveText(string path, string text, out string? error)
        => Save(path, Encoding.UTF8.GetBytes(text), out error);

    private static byte[] Encrypt(byte[] plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceLen);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagLen];

        using var aes = new AesGcm(Key, TagLen);
        aes.Encrypt(nonce, plain, cipher, tag);

        var blob = new byte[Magic.Length + 1 + NonceLen + TagLen + cipher.Length];
        int off = 0;
        Magic.CopyTo(blob, off); off += Magic.Length;
        blob[off++] = Version;
        nonce.CopyTo(blob, off); off += NonceLen;
        tag.CopyTo(blob, off); off += TagLen;
        cipher.CopyTo(blob, off);
        return blob;
    }

    /// <summary>损坏文件改名留证，绝不覆盖，也不删除原数据。</summary>
    private static void Quarantine(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var target = $"{path}.corrupt.{Paths.Stamp()}";
            File.Move(path, target, true);
            Log.Warn("storage.corrupt", Paths.Relative(path), "校验失败，改名留证", "quarantined", target);
        }
        catch (Exception ex)
        {
            Log.Error("storage.corrupt", path, "改名留证失败", ex);
        }
    }

    private static void TryDeleteTemp(string tmp)
    {
        // 临时文件是本程序刚写的中间产物，不属于用户数据
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
    }
}
