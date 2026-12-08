using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using MSLX.Plugin.QqWhitelist.Models;
using MSLX.SDK.IServices;

namespace MSLX.Plugin.QqWhitelist.Services;

/// <summary>
/// 白名单申请全流程业务协同服务
/// 负责校验、发信控制、按 3 种模式调度执行白名单以及审计入库
/// </summary>
public class WhitelistApplicationService
{
    private readonly QqWhitelistConfigService _configService;
    private readonly VerificationCodeManager _codeManager;
    private readonly EmailSenderService _emailService;
    private readonly MinecraftUuidResolver _uuidResolver;
    private readonly WhitelistFileWriter _fileWriter;
    private readonly WhitelistCommandExecutor _commandExecutor;
    private readonly PendingQueueManager _pendingQueue;
    private readonly IServiceProvider _serviceProvider;

    // QQ 号码验证：首位 1-9，长度 5 到 10 位纯数字
    private static readonly Regex QqRegex = new(@"^[1-9]\d{4,9}$", RegexOptions.Compiled);

    public WhitelistApplicationService(
        QqWhitelistConfigService configService,
        VerificationCodeManager codeManager,
        EmailSenderService emailService,
        MinecraftUuidResolver uuidResolver,
        WhitelistFileWriter fileWriter,
        WhitelistCommandExecutor commandExecutor,
        PendingQueueManager pendingQueue,
        IServiceProvider serviceProvider)
    {
        _configService = configService;
        _codeManager = codeManager;
        _emailService = emailService;
        _uuidResolver = uuidResolver;
        _fileWriter = fileWriter;
        _commandExecutor = commandExecutor;
        _pendingQueue = pendingQueue;
        _serviceProvider = serviceProvider;
    }

    private IInstanceLifecycleService? GetLifecycleService()
    {
        return _serviceProvider.GetService<IInstanceLifecycleService>();
    }

    public bool IsServerOnline(uint serverId)
    {
        var lifecycle = GetLifecycleService();
        return lifecycle?.IsServerRunning(serverId) ?? false;
    }

    /// <summary>
    /// 获取公开申请页面信息
    /// </summary>
    public PublicServerInfoDto? GetPublicInfo(string? slug, uint? serverId)
    {
        InstanceWhitelistConfig? config = null;
        if (!string.IsNullOrWhiteSpace(slug))
        {
            config = _configService.GetInstanceConfigBySlug(slug.Trim());
        }
        else if (serverId.HasValue && serverId.Value > 0)
        {
            config = _configService.GetInstanceConfig(serverId.Value);
        }

        if (config == null || !config.Enabled) return null;

        var server = SDK.MSLX.Config.Servers.GetServer(config.ServerId);
        var title = string.IsNullOrWhiteSpace(config.Title) 
            ? (server?.Name ?? $"实例 #{config.ServerId}") 
            : config.Title;

        var isOnline = IsServerOnline(config.ServerId);

        // 安全探测服务器真实图标 (server-icon.png)
        var hasIcon = false;
        string? iconUrl = null;
        if (server != null && !string.IsNullOrWhiteSpace(server.Base))
        {
            try
            {
                var baseDir = Path.GetFullPath(server.Base);
                var iconPath = Path.GetFullPath(Path.Combine(baseDir, "server-icon.png"));
                if (iconPath.StartsWith(baseDir, StringComparison.OrdinalIgnoreCase) && File.Exists(iconPath))
                {
                    hasIcon = true;
                    iconUrl = $"/api/plugin/mslx-plugin-qq-whitelist/whitelist/public/server-icon.png?slug={Uri.EscapeDataString(config.Slug)}";
                }
            }
            catch
            {
                // 忽略非受控路径探测异常
            }
        }

        return new PublicServerInfoDto
        {
            ServerId = config.ServerId,
            Title = title,
            Slug = config.Slug,
            Notice = config.Notice,
            Enabled = config.Enabled,
            IsServerOnline = isOnline,
            ExecutionMode = (int)config.ExecutionMode,
            MaxAccountsPerQq = config.MaxAccountsPerQq,
            AllowedNameRegex = config.AllowedNameRegex,
            HasServerIcon = hasIcon,
            ServerIconUrl = iconUrl,
            ReviewOnlineAccounts = config.ReviewOnlineAccounts,
            ReviewOfflineAccounts = config.ReviewOfflineAccounts
        };
    }

    /// <summary>
    /// 请求发送 QQ 邮箱验证码
    /// </summary>
    public async Task<(bool Success, string Message)> SendVerificationCodeAsync(
        string? slug,
        uint? serverId,
        string qq,
        string clientIp)
    {
        var cleanQq = qq?.Trim() ?? "";
        if (!QqRegex.IsMatch(cleanQq))
        {
            return (false, "QQ 号码格式不符合规范，请输入 5-10 位有效数字（首位非 0）");
        }

        var publicInfo = GetPublicInfo(slug, serverId);
        if (publicInfo == null || !publicInfo.Enabled)
        {
            return (false, "该服务器未开放白名单自助申请通道");
        }

        var config = _configService.GetInstanceConfig(publicInfo.ServerId);

        // 检查模式 2（仅在线时开放申请）
        if (config.ExecutionMode == WhitelistExecutionMode.OnlineOnly && !IsServerOnline(config.ServerId))
        {
            return (false, "服务器当前处于离线/维护状态，仅在服务器在线时开放申请");
        }

        // 检查该 QQ 绑定限额
        var boundCount = _configService.GetBoundAccountsCount(config.ServerId, cleanQq);
        if (boundCount >= config.MaxAccountsPerQq)
        {
            return (false, $"该 QQ 绑定的游戏角色已达到上限（最多 {config.MaxAccountsPerQq} 个）");
        }

        var smtp = _configService.GetSmtpConfig();
        if (string.IsNullOrWhiteSpace(smtp.FromEmail) || string.IsNullOrWhiteSpace(smtp.Password))
        {
            return (false, "系统发件配置未就绪，请联系管理员配置 SMTP 发信策略");
        }

        // 生成验证码
        var (codeOk, code, codeMsg) = _codeManager.GenerateCode(
            config.ServerId,
            cleanQq,
            clientIp,
            config.CodeExpireMinutes,
            config.CodeCooldownSeconds
        );

        if (!codeOk)
        {
            return (false, codeMsg);
        }

        // 发送邮件
        var targetEmail = $"{cleanQq}@qq.com";
        var sendResult = await _emailService.SendVerificationCodeAsync(
            smtp,
            targetEmail,
            publicInfo.Title,
            code,
            config.CodeExpireMinutes
        );

        return sendResult;
    }

    /// <summary>
    /// 提交白名单申请并执行添加
    /// </summary>
    public async Task<ApplyWhitelistResult> ApplyWhitelistAsync(
        string? slug,
        uint? serverId,
        string qq,
        string code,
        string username,
        string accountType,
        string clientIp,
        string reviewBaseUrl)
    {
        var cleanQq = qq?.Trim() ?? "";
        var cleanName = username?.Trim() ?? "";
        var cleanCode = code?.Trim() ?? "";

        if (!QqRegex.IsMatch(cleanQq))
        {
            return new ApplyWhitelistResult { Success = false, Message = "QQ 号码格式无效，请输入 5-10 位纯数字（首位非 0）" };
        }

        if (string.IsNullOrWhiteSpace(cleanCode))
        {
            return new ApplyWhitelistResult { Success = false, Message = "请输入 6 位验证码" };
        }

        var publicInfo = GetPublicInfo(slug, serverId);
        if (publicInfo == null || !publicInfo.Enabled)
        {
            return new ApplyWhitelistResult { Success = false, Message = "该服务器未开放白名单申请通道" };
        }

        var config = _configService.GetInstanceConfig(publicInfo.ServerId);
        var server = SDK.MSLX.Config.Servers.GetServer(config.ServerId);
        if (server == null)
        {
            return new ApplyWhitelistResult { Success = false, Message = "目标服务器实例不存在" };
        }

        // 游戏名正则校验
        var nameRegex = new Regex(config.AllowedNameRegex);
        if (!nameRegex.IsMatch(cleanName))
        {
            return new ApplyWhitelistResult { Success = false, Message = "游戏名不符合格式要求，请输入合法的游戏 ID" };
        }

        // 账号类型：online = 正版账号；offline = 离线账号；留空时沿用旧的自动判断逻辑
        var cleanType = accountType?.Trim().ToLowerInvariant() ?? "";
        bool? declaredOnline = cleanType switch
        {
            "" => null,
            "online" => true,
            "offline" => false,
            _ => null
        };

        if (cleanType.Length > 0 && declaredOnline == null)
        {
            return new ApplyWhitelistResult { Success = false, Message = "账号类型参数无效，请选择正版账号或离线账号" };
        }

        var serverOnlineMode = _uuidResolver.IsServerOnlineMode(server.Base);
        if (declaredOnline == false && serverOnlineMode && !config.HybridServer)
        {
            return new ApplyWhitelistResult
            {
                Success = false,
                Message = "该服务器开启了正版验证，离线账号无法进入，请选择正版账号后重新申请"
            };
        }

        // 检查模式 2（仅在线时开放申请）
        var isOnline = IsServerOnline(config.ServerId);
        if (config.ExecutionMode == WhitelistExecutionMode.OnlineOnly && !isOnline)
        {
            return new ApplyWhitelistResult { Success = false, Message = "服务器当前处于离线/维护状态，仅在服务器在线时开放申请" };
        }

        // 检查是否已被绑定
        if (_configService.IsPlayerAlreadyBound(config.ServerId, cleanName))
        {
            return new ApplyWhitelistResult { Success = false, Message = $"游戏角色 '{cleanName}' 已在白名单中，无需重复申请" };
        }

        // 检查 QQ 绑定配额
        var boundCount = _configService.GetBoundAccountsCount(config.ServerId, cleanQq);
        if (boundCount >= config.MaxAccountsPerQq)
        {
            return new ApplyWhitelistResult { Success = false, Message = $"该 QQ 绑定的游戏角色已达上限（最多 {config.MaxAccountsPerQq} 个）" };
        }

        // 校验验证码
        var (codeValid, verifyMsg) = _codeManager.VerifyCode(config.ServerId, cleanQq, cleanCode);
        if (!codeValid)
        {
            return new ApplyWhitelistResult { Success = false, Message = verifyMsg };
        }

        // 解析 UUID：玩家显式选择了账号类型时严格按其类型解析，未选择时沿用旧行为
        var isOnlineAccount = declaredOnline ?? serverOnlineMode;
        var uuid = declaredOnline == null
            ? await _uuidResolver.ResolvePlayerUuidAsync(server.Base, cleanName)
            : await _uuidResolver.ResolveUuidByAccountTypeAsync(server.Base, cleanName, isOnlineAccount);

        if (string.IsNullOrWhiteSpace(uuid))
        {
            return new ApplyWhitelistResult
            {
                Success = false,
                Message = $"未在 Mojang 正版档案中找到 '{cleanName}'，请确认名称拼写，或改选离线账号后重新申请"
            };
        }

        var needReview = isOnlineAccount ? config.ReviewOnlineAccounts : config.ReviewOfflineAccounts;

        // 需要审核：先落库为待审核并邮件通知管理员，通过后才写入白名单
        if (needReview)
        {
            var pendingRecord = new WhitelistRecord
            {
                ServerId = config.ServerId,
                Qq = cleanQq,
                PlayerName = cleanName,
                PlayerUuid = uuid,
                CreatedAt = DateTime.UtcNow,
                ClientIp = clientIp,
                Status = "PendingReview",
                AppliedMode = (int)config.ExecutionMode,
                IsOnlineAccount = isOnlineAccount,
                ReviewToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                ReviewRequestedAt = DateTime.UtcNow
            };

            _configService.AddRecord(pendingRecord);

            var (mailOk, mailMsg) = await SendReviewNotificationAsync(
                config,
                publicInfo.Title,
                pendingRecord,
                reviewBaseUrl);

            if (!mailOk)
            {
                // 通知发不出去，撤销这条待审核记录，避免留下管理员看不到的悬空申请
                _configService.RemoveRecord(config.ServerId, pendingRecord.Id);
                return new ApplyWhitelistResult
                {
                    Success = false,
                    Message = $"审核通知发送失败，申请未提交：{mailMsg}"
                };
            }

            var pendingTypeLabel = isOnlineAccount ? "正版账号" : "离线账号";
            return new ApplyWhitelistResult
            {
                Success = true,
                Message = $"{pendingTypeLabel}申请已提交，已邮件通知管理员审核。审核通过后白名单才会生效。",
                PlayerName = cleanName,
                PlayerUuid = uuid,
                Status = "PendingReview"
            };
        }

        // 离线账号未开启审核：直接写入白名单（在线模式下不能用 /whitelist add）
        if (!isOnlineAccount)
        {
            var offlineRes = await ApplyOfflineWhitelistAsync(config, server.Base, cleanName, uuid, isOnline);
            if (!offlineRes.Success)
            {
                return new ApplyWhitelistResult { Success = false, Message = offlineRes.Message };
            }

            var offlineRecord = new WhitelistRecord
            {
                ServerId = config.ServerId,
                Qq = cleanQq,
                PlayerName = cleanName,
                PlayerUuid = uuid,
                CreatedAt = DateTime.UtcNow,
                ClientIp = clientIp,
                Status = offlineRes.Status,
                AppliedMode = (int)config.ExecutionMode,
                IsOnlineAccount = false
            };

            _configService.AddRecord(offlineRecord);
            if (offlineRecord.Status == "Pending")
            {
                _pendingQueue.Enqueue(offlineRecord);
            }

            await NotifyApplicantAsync(offlineRecord, true, "白名单已生效，现在即可使用该游戏 ID 进服");
            await NotifyAdminsForOnlineApplyAsync(config, publicInfo.Title, offlineRecord, offlineRecord.Status);

            return new ApplyWhitelistResult
            {
                Success = true,
                Message = $"恭喜，白名单申请成功！已按离线账号的 UUID 写入白名单，您现在可以使用游戏 ID '{cleanName}' 登录服务器。",
                PlayerName = cleanName,
                PlayerUuid = uuid,
                Status = offlineRecord.Status
            };
        }

        var commandTemplate = config.GetCommandTemplate(true);

        var finalStatus = "Active";

        // 按 3 种模式调度执行
        switch (config.ExecutionMode)
        {
            case WhitelistExecutionMode.DirectFile: // 模式 1：在线发指令并落盘，离线精准改写 whitelist.json
                if (isOnline)
                {
                    _commandExecutor.ExecuteAddCommand(config.ServerId, commandTemplate, cleanName, uuid);
                }
                else
                {
                    var fileRes = _fileWriter.AddPlayer(server.Base, cleanName, uuid);
                    if (!fileRes.Success)
                    {
                        return new ApplyWhitelistResult { Success = false, Message = fileRes.Message };
                    }
                }
                break;

            case WhitelistExecutionMode.OnlineOnly: // 模式 2：仅在线时执行
                _commandExecutor.ExecuteAddCommand(config.ServerId, commandTemplate, cleanName, uuid);
                break;

            case WhitelistExecutionMode.QueueReplay: // 模式 3：在线发指令，离线入队开机重放
                if (isOnline)
                {
                    _commandExecutor.ExecuteAddCommand(config.ServerId, commandTemplate, cleanName, uuid);
                }
                else
                {
                    finalStatus = "Pending";
                }
                break;
        }

        // 写入审计记录
        var record = new WhitelistRecord
        {
            ServerId = config.ServerId,
            Qq = cleanQq,
            PlayerName = cleanName,
            PlayerUuid = uuid,
            CreatedAt = DateTime.UtcNow,
            ClientIp = clientIp,
            Status = finalStatus,
            AppliedMode = (int)config.ExecutionMode,
            IsOnlineAccount = isOnlineAccount
        };

        _configService.AddRecord(record);

        // 如果是模式 3 且离线，压入开机就绪重放队列
        if (finalStatus == "Pending")
        {
            _pendingQueue.Enqueue(record);
        }

        var accountLabel = isOnlineAccount ? "正版账号" : "离线账号";

        // 正版账号即时生效，同样给申请人发一封结果通知
        await NotifyApplicantAsync(
            record,
            true,
            finalStatus == "Pending"
                ? "申请已登记，服务器开机就绪后将自动载入白名单"
                : "白名单已生效，现在即可使用该游戏 ID 进服");

        // 同时知会管理员（仅通知，不阻塞申请结果）
        await NotifyAdminsForOnlineApplyAsync(config, publicInfo.Title, record, finalStatus);

        var successMsg = finalStatus == "Pending"
            ? $"白名单申请已登记！当前服务器离线，系统将在开机就绪后自动为您载入白名单。"
            : $"恭喜，白名单申请成功！已按{accountLabel}的 UUID 写入白名单，您现在可以使用游戏 ID '{cleanName}' 登录服务器。";

        return new ApplyWhitelistResult
        {
            Success = true,
            Message = successMsg,
            PlayerName = cleanName,
            PlayerUuid = uuid,
            Status = finalStatus
        };
    }

    /// <summary>
    /// 管理员手动撤销白名单
    /// </summary>
    public bool RevokeWhitelist(uint serverId, string recordId)
    {
        var records = _configService.GetRecordsByServerId(serverId);
        var target = records.FirstOrDefault(x => x.Id == recordId);
        if (target == null) return false;

        var server = SDK.MSLX.Config.Servers.GetServer(serverId);
        if (server != null)
        {
            var config = _configService.GetInstanceConfig(serverId);
            var removeTemplate = DeriveRemoveTemplate(config.GetCommandTemplate(target.IsOnlineAccount));
            var isOnline = IsServerOnline(serverId);

            // 先删文件：即使指令执行或重载失败，重启后也不会被内存里的旧名单写回
            _fileWriter.RemovePlayer(server.Base, target.PlayerName);

            if (isOnline)
            {
                _commandExecutor.ExecuteRemoveCommand(serverId, removeTemplate, target.PlayerName, target.PlayerUuid);
            }
        }

        return _configService.RemoveRecord(serverId, recordId);
    }

    /// <summary>
    /// 由「添加」模板推导出「移除」模板，保证正版与离线各自用对应的插件指令
    /// 例如 easywhitelist add {username} -> easywhitelist remove {username}
    /// </summary>
    private static string DeriveRemoveTemplate(string? addTemplate)
    {
        var template = (addTemplate ?? "").Trim();
        var idx = template.IndexOf("add", StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var candidate = template[..idx] + "remove" + template[(idx + 3)..];
            if (candidate.Contains("{username}", StringComparison.OrdinalIgnoreCase)) return candidate;
        }

        return "whitelist remove {username}";
    }

    /// <summary>
    /// 向管理员发送离线账号审核通知
    /// </summary>
    private async Task<(bool Success, string Message)> SendReviewNotificationAsync(
        InstanceWhitelistConfig config,
        string serverTitle,
        WhitelistRecord record,
        string reviewBaseUrl)
    {
        var smtp = _configService.GetSmtpConfig();
        var adminMails = SplitEmails(config.ReviewEmail);
        if (adminMails.Count == 0)
        {
            adminMails = SplitEmails(smtp.FromEmail);
        }

        var baseUrl = string.IsNullOrWhiteSpace(reviewBaseUrl) ? "" : reviewBaseUrl.TrimEnd('/');
        var approveUrl = $"{baseUrl}/api/plugin/mslx-plugin-qq-whitelist/whitelist/public/review?token={record.ReviewToken}&action=approve";
        var rejectUrl = $"{baseUrl}/api/plugin/mslx-plugin-qq-whitelist/whitelist/public/review?token={record.ReviewToken}&action=reject";

        return await _emailService.SendReviewRequestAsync(
            smtp,
            adminMails,
            serverTitle,
            record.IsOnlineAccount ? "正版账号" : "离线账号",
            record.PlayerName,
            record.PlayerUuid,
            record.Qq,
            approveUrl,
            rejectUrl,
            record.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));
    }

    private static List<string> SplitEmails(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();

        return raw
            .Split(new[] { ',', ';', ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Contains('@'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 按审核令牌处理离线账号申请（邮件一键审核）
    /// </summary>
    /// <summary>
    /// 该审核令牌对应的实例是否设置了审核口令
    /// </summary>
    public bool IsReviewPasswordRequired(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;

        var record = _configService.GetAllRecords()
            .FirstOrDefault(x => string.Equals(x.ReviewToken, token.Trim(), StringComparison.Ordinal));

        if (record == null) return false;

        var config = _configService.GetInstanceConfig(record.ServerId);
        return !string.IsNullOrWhiteSpace(config.ReviewPasswordHash);
    }

    public async Task<(bool Success, string Message)> ReviewByTokenAsync(string? token, bool approve, string? password, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return (false, "审核令牌无效");
        }

        var record = _configService.GetAllRecords()
            .FirstOrDefault(x => string.Equals(x.ReviewToken, token.Trim(), StringComparison.Ordinal));

        if (record == null)
        {
            return (false, "审核链接无效或已被处理");
        }

        if (record.Status != "PendingReview")
        {
            return (false, "该申请已被处理，无需重复审核");
        }

        var config = _configService.GetInstanceConfig(record.ServerId);
        if (!string.IsNullOrWhiteSpace(config.ReviewPasswordHash) &&
            !QqWhitelistConfigService.VerifyPassword(password, config.ReviewPasswordHash))
        {
            return (false, "审核口令错误，本次审核未执行");
        }

        return await ReviewRecordAsync(record, approve, reason);
    }

    /// <summary>
    /// 管理员在面板中按记录 ID 处理离线账号申请
    /// </summary>
    public async Task<(bool Success, string Message)> ReviewByIdAsync(uint serverId, string recordId, bool approve, string? reason = null)
    {
        var record = _configService.GetRecordsByServerId(serverId).FirstOrDefault(x => x.Id == recordId);
        if (record == null) return (false, "目标记录不存在");
        if (record.Status != "PendingReview") return (false, "该申请不是待审核状态");

        return await ReviewRecordAsync(record, approve, reason);
    }

    /// <summary>
    /// 把离线账号写入白名单：优先使用自定义离线指令模板（如 EasyWhitelist），
    /// 未配置或执行失败时直接改写 whitelist.json 并让服务端重载
    /// </summary>
    private async Task<(bool Success, string Message, string Status)> ApplyOfflineWhitelistAsync(
        InstanceWhitelistConfig config,
        string serverBasePath,
        string username,
        string uuid,
        bool serverRunning)
    {
        if (!serverRunning && config.ExecutionMode == WhitelistExecutionMode.OnlineOnly)
        {
            return (false, "服务器当前离线，无法下发指令，请开机后再试", "");
        }

        var offlineTemplate = config.GetCommandTemplate(false);
        var isVanillaWhitelist = offlineTemplate
            .TrimStart()
            .StartsWith("whitelist add", StringComparison.OrdinalIgnoreCase);

        if (!isVanillaWhitelist && serverRunning)
        {
            _commandExecutor.ExecuteAddCommand(config.ServerId, offlineTemplate, username, uuid);

            // 给服务端一点时间落盘，再确认是否真的写进了文件
            await Task.Delay(800);
            var written = _fileWriter.ReadWhitelist(serverBasePath)
                .Any(x => string.Equals(x.Name, username, StringComparison.OrdinalIgnoreCase));

            if (written)
            {
                return (true, "白名单已生效", "Active");
            }
        }

        var fileRes = _fileWriter.AddPlayer(serverBasePath, username, uuid);
        if (!fileRes.Success)
        {
            return (false, fileRes.Message, "");
        }

        if (serverRunning && !_commandExecutor.ExecuteReload(config.ServerId))
        {
            // 重载失败必须回滚：否则服务端停机时会用内存里的旧名单覆盖掉这条记录
            _fileWriter.RemovePlayer(serverBasePath, username);
            return (false, "白名单文件已写入，但服务端重载失败，已回滚，请稍后重试", "");
        }

        return (true, "白名单已生效", "Active");
    }

    private async Task<(bool Success, string Message)> ReviewRecordAsync(WhitelistRecord record, bool approve, string? reason = null)
    {
        if (!approve)
        {
            var cleanReason = (reason ?? "").Trim();
            record.Status = "Rejected";
            record.ReviewToken = "";
            record.RejectReason = cleanReason;
            _configService.UpdateRecord(record);
            await NotifyApplicantAsync(
                record,
                false,
                string.IsNullOrWhiteSpace(cleanReason)
                    ? "管理员审核后未通过，如有疑问请联系服务器管理员"
                    : $"驳回理由：{cleanReason}");
            return (true, $"已驳回玩家 {record.PlayerName} 的离线账号申请");
        }

        var config = _configService.GetInstanceConfig(record.ServerId);
        var server = SDK.MSLX.Config.Servers.GetServer(record.ServerId);
        if (server == null)
        {
            return (false, "目标服务器实例不存在，无法写入白名单");
        }

        // 审核时再次确认同名角色没有被其他申请占用
        var conflict = _configService.GetAllRecords().Any(x =>
            x.ServerId == record.ServerId &&
            x.Id != record.Id &&
            (x.Status == "Active" || x.Status == "Pending") &&
            string.Equals(x.PlayerName.Trim(), record.PlayerName.Trim(), StringComparison.OrdinalIgnoreCase));

        if (conflict)
        {
            record.Status = "Rejected";
            record.ReviewToken = "";
            _configService.UpdateRecord(record);
            return (false, $"角色 {record.PlayerName} 已在白名单中，本次申请已自动驳回");
        }

        // 离线账号：不能走 /whitelist add（在线模式下会按正版档案解析名字）
        if (!record.IsOnlineAccount)
        {
            var offlineApplied = await ApplyOfflineWhitelistAsync(
                config,
                server.Base,
                record.PlayerName,
                record.PlayerUuid,
                IsServerOnline(record.ServerId));

            if (!offlineApplied.Success)
            {
                return (false, offlineApplied.Message);
            }

            record.Status = "Active";
            record.ReviewToken = "";
            _configService.UpdateRecord(record);

            await NotifyApplicantAsync(record, true, "已通过审核，白名单已生效，现在即可进服");
            return (true, $"已通过 {record.PlayerName} 的离线账号申请，白名单已生效");
        }

        var isOnline = IsServerOnline(record.ServerId);
        var template = config.GetCommandTemplate(true);
        var newStatus = "Active";

        switch (config.ExecutionMode)
        {
            case WhitelistExecutionMode.DirectFile:
                if (isOnline)
                {
                    _commandExecutor.ExecuteAddCommand(record.ServerId, template, record.PlayerName, record.PlayerUuid);
                }
                else
                {
                    var fileRes = _fileWriter.AddPlayer(server.Base, record.PlayerName, record.PlayerUuid);
                    if (!fileRes.Success)
                    {
                        return (false, fileRes.Message);
                    }
                }
                break;

            case WhitelistExecutionMode.OnlineOnly:
                if (!isOnline)
                {
                    return (false, "服务器当前离线，无法下发指令，请开机后再审核通过");
                }
                _commandExecutor.ExecuteAddCommand(record.ServerId, template, record.PlayerName, record.PlayerUuid);
                break;

            case WhitelistExecutionMode.QueueReplay:
                if (isOnline)
                {
                    _commandExecutor.ExecuteAddCommand(record.ServerId, template, record.PlayerName, record.PlayerUuid);
                }
                else
                {
                    newStatus = "Pending";
                }
                break;
        }

        record.Status = newStatus;
        record.ReviewToken = "";
        _configService.UpdateRecord(record);

        if (newStatus == "Pending")
        {
            _pendingQueue.Enqueue(record);
            await NotifyApplicantAsync(record, true, "已通过审核，服务器开机就绪后将自动载入白名单");
            return (true, $"已通过 {record.PlayerName} 的申请，服务器开机就绪后将自动载入白名单");
        }

        await NotifyApplicantAsync(record, true, "已通过审核，白名单已生效，现在即可进服");
        return (true, $"已通过 {record.PlayerName} 的离线账号申请，白名单已生效");
    }

    /// <summary>
    /// 正版账号自动通过后知会管理员，仅作通知，失败不影响申请结果
    /// </summary>
    private async Task NotifyAdminsForOnlineApplyAsync(
        InstanceWhitelistConfig config,
        string serverTitle,
        WhitelistRecord record,
        string status)
    {
        try
        {
            var smtp = _configService.GetSmtpConfig();
            if (string.IsNullOrWhiteSpace(smtp.FromEmail) || string.IsNullOrWhiteSpace(smtp.Password))
            {
                return;
            }

            var adminMails = SplitEmails(config.ReviewEmail);
            if (adminMails.Count == 0)
            {
                adminMails = SplitEmails(smtp.FromEmail);
            }

            var note = status == "Pending"
                ? "已登记，等待服务器开机就绪后自动载入"
                : "已即时写入白名单";

            var (ok, msg) = await _emailService.SendAdminNoticeAsync(
                smtp,
                adminMails,
                serverTitle,
                record.PlayerName,
                record.PlayerUuid,
                record.Qq,
                record.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                note);

            if (!ok)
            {
                SDK.MSLX.Logger.Warn($"[QqWhitelist] {msg}");
            }
        }
        catch (Exception ex)
        {
            SDK.MSLX.Logger.Warn($"[QqWhitelist] 发送正版账号知会邮件异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 向申请人的 QQ 邮箱投递审核结果通知，失败仅记录日志，不影响审核结果
    /// </summary>
    private async Task NotifyApplicantAsync(WhitelistRecord record, bool approved, string detail)
    {
        try
        {
            var smtp = _configService.GetSmtpConfig();
            if (string.IsNullOrWhiteSpace(smtp.FromEmail) || string.IsNullOrWhiteSpace(smtp.Password))
            {
                return;
            }

            var config = _configService.GetInstanceConfig(record.ServerId);
            var server = SDK.MSLX.Config.Servers.GetServer(record.ServerId);
            var title = string.IsNullOrWhiteSpace(config.Title)
                ? (server?.Name ?? $"实例 #{record.ServerId}")
                : config.Title;

            var (ok, msg) = await _emailService.SendApplicationResultAsync(
                smtp,
                $"{record.Qq}@qq.com",
                title,
                record.PlayerName,
                approved,
                detail);

            if (!ok)
            {
                SDK.MSLX.Logger.Warn($"[QqWhitelist] {msg}");
            }
        }
        catch (Exception ex)
        {
            SDK.MSLX.Logger.Warn($"[QqWhitelist] 发送审核结果通知异常: {ex.Message}");
        }
    }
}
