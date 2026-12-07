namespace MSLX.Plugin.QqWhitelist.Models;

/// <summary>
/// 白名单申请与执行模式
/// </summary>
public enum WhitelistExecutionMode
{
    /// <summary>
    /// 模式 1（默认）：在线/离线均可申请（改写配置文件模式）
    /// 在线时发指令并重载，离线时根据离线/正版 UUID 算法精准读写 whitelist.json
    /// </summary>
    DirectFile = 1,

    /// <summary>
    /// 模式 2：仅在线时可申请
    /// 仅当服务器完全启动就绪时才允许提交，关机时阻断申请并提示维护
    /// </summary>
    OnlineOnly = 2,

    /// <summary>
    /// 模式 3：在线/离线均可申请（开启后填充模式）
    /// 离线时登记为待处理，开机捕获 Done 日志就绪后自动批量补发控制台指令
    /// </summary>
    QueueReplay = 3
}

/// <summary>
/// 实例级别的白名单配置模型
/// </summary>
public class InstanceWhitelistConfig
{
    /// <summary>
    /// 关联的实例 ID
    /// </summary>
    public uint ServerId { get; set; }

    /// <summary>
    /// 是否开启自助申请白名单
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// 自定义公开 URL 访问别名（如 survival -> /public/whitelist/survival）
    /// </summary>
    public string Slug { get; set; } = "";

    /// <summary>
    /// 服务器自定义显示昵称（展示在公开申请页面顶栏，留空则默认使用实例名）
    /// </summary>
    public string Title { get; set; } = "";

    /// <summary>
    /// 申请须知与规则公告（展示在公开页面的提示卡片）
    /// </summary>
    public string Notice { get; set; } = "请如实填写 QQ 号及 Minecraft 游戏 ID，严禁作弊或利用白名单扰乱服务器秩序。";

    /// <summary>
    /// 白名单申请与执行模式（默认模式 1：改写配置文件）
    /// </summary>
    public WhitelistExecutionMode ExecutionMode { get; set; } = WhitelistExecutionMode.DirectFile;

    /// <summary>
    /// 通用控制台执行的白名单指令模板（支持占位符：{username}, {uuid}）
    /// 保留用于旧配置兼容，新配置请优先使用按账号类型区分的模板
    /// </summary>
    public string CommandTemplate { get; set; } = "whitelist add {username}";

    /// <summary>
    /// 正版（在线验证）账号使用的控制台指令模板，留空时回退到通用模板
    /// </summary>
    public string OnlineCommandTemplate { get; set; } = "";

    /// <summary>
    /// 离线账号使用的控制台指令模板，留空时回退到通用模板
    /// </summary>
    public string OfflineCommandTemplate { get; set; } = "";

    /// <summary>
    /// 单个 QQ 号允许绑定的最大游戏角色数量（默认 1）
    /// </summary>
    public int MaxAccountsPerQq { get; set; } = 1;

    /// <summary>
    /// 游戏名格式校验正则表达式（默认 Minecraft Java 版 3-16 位字母数字下划线）
    /// </summary>
    public string AllowedNameRegex { get; set; } = @"^[a-zA-Z0-9_]{3,16}$";

    /// <summary>
    /// 验证码有效时长（分钟，默认 5）
    /// </summary>
    public int CodeExpireMinutes { get; set; } = 5;

    /// <summary>
    /// 发送验证码冷却时间（秒，默认 60）
    /// </summary>
    public int CodeCooldownSeconds { get; set; } = 60;

    /// <summary>
    /// 离线账号申请的人工审核收件邮箱，多个地址使用逗号、分号或空格分隔
    /// 留空时回退到全局 SMTP 的发件邮箱
    /// </summary>
    public string ReviewEmail { get; set; } = "";

    /// <summary>
    /// 是否为正版/离线混合服务器
    /// 开启后正版与离线账号均可提交申请，不再按 server.properties 的 online-mode 阻断离线申请
    /// </summary>
    public bool HybridServer { get; set; } = false;

    /// <summary>
    /// 离线账号邮件审核口令的哈希（格式：salt:hash，PBKDF2-SHA256）
    /// 为空表示未设置口令，邮件审核链接可直接处理；设置后必须在审核页面输入口令
    /// </summary>
    public string ReviewPasswordHash { get; set; } = "";

    /// <summary>
    /// 正版账号申请是否需要管理员审核（默认关闭，即时生效并知会管理员）
    /// </summary>
    public bool ReviewOnlineAccounts { get; set; } = false;

    /// <summary>
    /// 离线账号申请是否需要管理员审核（默认开启）
    /// </summary>
    public bool ReviewOfflineAccounts { get; set; } = true;

    /// <summary>
    /// 按账号类型取用对应的控制台指令模板，未单独配置时回退到通用模板
    /// </summary>
    public string GetCommandTemplate(bool isOnlineAccount)
    {
        var specific = isOnlineAccount ? OnlineCommandTemplate : OfflineCommandTemplate;
        if (!string.IsNullOrWhiteSpace(specific)) return specific.Trim();

        return string.IsNullOrWhiteSpace(CommandTemplate) ? "whitelist add {username}" : CommandTemplate.Trim();
    }
}
