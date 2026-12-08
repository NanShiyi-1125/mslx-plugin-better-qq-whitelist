namespace MSLX.Plugin.QqWhitelist.Models;

/// <summary>
/// 白名单申请与审计记录
/// </summary>
public class WhitelistRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public uint ServerId { get; set; }
    public string Qq { get; set; } = "";
    public string PlayerName { get; set; } = "";
    public string PlayerUuid { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string ClientIp { get; set; } = "";
    
    /// <summary>
    /// 状态：Active (生效中), Pending (待开机就绪补发), Revoked (已撤销/移除)
    /// </summary>
    public string Status { get; set; } = "Active";

    /// <summary>
    /// 申请时所用的模式
    /// </summary>
    public int AppliedMode { get; set; } = 1;

    /// <summary>
    /// 申请时声明的账号类型：true = 正版（在线验证）账号，false = 离线账号
    /// </summary>
    public bool IsOnlineAccount { get; set; } = true;

    /// <summary>
    /// 离线账号人工审核令牌，仅 Status = PendingReview 时有效
    /// </summary>
    public string ReviewToken { get; set; } = "";

    /// <summary>
    /// 待审核申请的提交时间（UTC），用于审核邮件展示与过期判断
    /// </summary>
    public DateTime? ReviewRequestedAt { get; set; }

    /// <summary>
    /// 驳回理由（可选），会随结果通知邮件发送给申请人
    /// </summary>
    public string RejectReason { get; set; } = "";
}
