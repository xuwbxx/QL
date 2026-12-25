using DataFactory.KingBase;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Model.Base;
using QL.PreAssembled.Models;
using Service.PreAssembled;
using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tool;

namespace QL.PreAssembled.Controllers
{
    [Authorize]
    public class HomeController : Controller
    {
        // 平台提供的永久测试 Token（仅用于测试程伟账号），与平台端 SSOService 中的 TestToken 一致，豁免重放防护
        private const string PlatformTestToken = "dilnamXTCvEQROpANmrOe9QxSBrE8e9gBCQ4f1N6vKSDxn/PoQPmybiXTegbaihjI0Rrzr751devOg72IvHVDs2V1aMMnTK/JNuoVayErAsqx+b/vMfcsezKGJA+xz+Vulf029TyrL/IJgjp1Zf086N+6Nhf/XlH/EMg5GILtRMJNiUknYPLWRtPMuOsm7eLem7s3dXVRvLkZYXieMfUDp1nHHBZ0SQVvBciXviSal1kbsuWzhiSifZkz90X12Ep/JfMHVuH0/6Vko6+i4GEt3Hcw1QhJxszQd4lJItUiC58DNBBLM7Z0ECiZiw1db1Y6zUwxH0eEmEFipTemXlHw1u/CiL/qve3BRxO8vOCgVP6Odc92sVQIeEaG+IovTEkGDH5pRSp9CZxcIzS8yK48CdiFRKGQl1QCnh6KPr80sgqsAlTWE6WYdmHjv5X0zrdPYWbYI8lDP9LzaytOaMEXUbKyOxUHoLPC349k2L/JO04VJgORCWaj82QC9g9uJS3N9t+SI7VZzc0PFEh4ubHX63sdWaFPr1CjLRrQYTFN9EwC1nbGNHvXOfO5wUp8Bpm";

        private readonly ILogger<HomeController> _logger;
        private readonly SysUserService _userService;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IMemoryCache _cache;

        public HomeController(
            ILogger<HomeController> logger,
            SysUserService userService,
            IHttpClientFactory httpClientFactory,
            IMemoryCache cache)
        {
            _logger = logger;
            _userService = userService;
            _httpClientFactory = httpClientFactory;
            _cache = cache;
        }

        public IActionResult Index()
        {
            return View();
        }

        [AllowAnonymous]
        public IActionResult Login()
        {
            return View();
        }

        [AllowAnonymous]
        public IActionResult Logout()
        {
            return View();
        }

        [AllowAnonymous]
        public IActionResult Accessdenied()
        {
            return View();
        }

        /// <summary>
        /// 平台单点登录入口：GET /Home/SsoRedirect?Token=xxx
        /// 到平台 VerifyToken 验证令牌，按手机号匹配本系统用户（员工编号兜底）后登录
        /// </summary>
        [AllowAnonymous]
        [HttpGet]
        public async Task<IActionResult> SsoRedirect(string? Token)
        {
            // 平台令牌可能含 '+'，经 URL 解码后会变成空格，需还原
            var token = Token?.Trim().Replace(" ", "+");
            if (string.IsNullOrWhiteSpace(token))
            {
                return SsoError("缺少登录令牌，请从平台重新进入");
            }

            // 令牌去重（重放防护）：同一令牌 1 小时内只接受一次；平台永久测试令牌豁免，便于测试账号反复登录
            var isPlatformTestToken = string.Equals(token, PlatformTestToken, StringComparison.Ordinal);
            var replayProtectionEnabled = !isPlatformTestToken && IsTokenReplayProtectionEnabled();
            var tokenCacheKey = "Sso:Token:" + ComputeTokenFingerprint(token);
            if (replayProtectionEnabled && _cache.TryGetValue(tokenCacheKey, out _))
            {
                return SsoError("登录令牌已使用或已失效，请从平台重新进入；如需切换账号，请先退出当前账号后重新获取链接");
            }

            BaseApiReturn<SSOUserInfo>? verifyResult;
            try
            {
                var responseJson = await RequestSsoVerificationAsync(token);
                verifyResult = JsonUtils.Deserialize<BaseApiReturn<SSOUserInfo>>(responseJson);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("单点登录验证超时");
                return SsoError("身份验证超时，请稍后重试");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "单点登录验证异常");
                return SsoError("身份验证失败，请稍后重试");
            }

            if (verifyResult == null)
            {
                return SsoError("身份验证失败，请稍后重试");
            }
            if (!verifyResult.Success)
            {
                return SsoError(string.IsNullOrWhiteSpace(verifyResult.Message)
                    ? "身份验证失败，请从平台重新进入"
                    : verifyResult.Message!);
            }

            var ssoUser = verifyResult.Data;
            if (ssoUser == null || string.IsNullOrWhiteSpace(ssoUser.Phone))
            {
                return SsoError("身份信息错误：未获取到手机号，请从平台重新进入");
            }

            try
            {
                // 按手机号精确匹配（仅 Status == 1 的已提交用户）
                var mobileUsers = _userService.GetSubmittedUsersByMobile(ssoUser.Phone);
                if (mobileUsers.Count > 1)
                {
                    return SsoError("手机号对应多个账号，请联系管理员");
                }

                sys_userinfo? user = mobileUsers.FirstOrDefault();
                if (user == null && !string.IsNullOrWhiteSpace(ssoUser.UserCode))
                {
                    // 手机号未命中时按员工编号兜底
                    var empNoUsers = _userService.GetSubmittedUsersByEmpNo(ssoUser.UserCode);
                    if (empNoUsers.Count > 1)
                    {
                        return SsoError("员工编号对应多个账号，请联系管理员");
                    }
                    user = empNoUsers.FirstOrDefault();
                }

                if (user == null)
                {
                    return SsoError("无此用户：账号未在本系统开通，请联系管理员");
                }

                var claims = new List<Claim>
                {
                    new Claim(ClaimTypes.NameIdentifier, user.Account ?? ""),
                    new Claim(ClaimTypes.Name, user.Name ?? user.Account ?? ""),
                    new Claim("DeptName", user.DeptName ?? ""),
                    new Claim("DeptOID", user.DeptOID ?? "")
                };

                var claimsIdentity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
                await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(claimsIdentity));

                // 仅在登录成功后标记令牌已使用，避免账号匹配失败等场景提前消耗令牌
                if (replayProtectionEnabled)
                {
                    _cache.Set(tokenCacheKey, true, TimeSpan.FromHours(1));
                }

                try
                {
                    _userService.UpdateLastLoginTime(user.ID);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "单点登录更新最后登录时间失败，用户ID: {UserId}", user.ID);
                }

                return Redirect("/");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "单点登录用户匹配或登录异常");
                return SsoError("登录处理失败，请稍后重试");
            }
        }

        [AllowAnonymous]
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error()
        {
            return View(new ErrorViewModel { RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier });
        }

        private async Task<string> RequestSsoVerificationAsync(string token)
        {
            var verifyUrl = AppSettingUtils.GetSetting("AppSettings:Sso:VerifyTokenUrl");
            if (string.IsNullOrWhiteSpace(verifyUrl))
            {
                throw new InvalidOperationException("未配置单点登录验证接口地址");
            }

            var timeoutSeconds = 10;
            var timeoutSetting = AppSettingUtils.GetSetting("AppSettings:Sso:TimeoutSeconds");
            if (int.TryParse(timeoutSetting, out var parsedTimeout) && parsedTimeout > 0)
            {
                timeoutSeconds = parsedTimeout;
            }

            // 请求体仅包含 Token、Requester 两个字段
            var requestBody = new { Token = token, Requester = (string?)null };
            var requestJson = JsonSerializer.Serialize(requestBody);

            using var content = new StringContent(requestJson, Encoding.UTF8, "application/json");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            var client = _httpClientFactory.CreateClient();
            client.Timeout = Timeout.InfiniteTimeSpan;

            using var response = await client.PostAsync(verifyUrl, content, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"验证接口返回异常状态码: {(int)response.StatusCode}");
            }

            return await response.Content.ReadAsStringAsync(cts.Token);
        }

        private static string ComputeTokenFingerprint(string token)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            return Convert.ToHexString(bytes);
        }

        private static bool IsTokenReplayProtectionEnabled()
        {
            var raw = AppSettingUtils.GetSetting("AppSettings:Sso:EnableReplayProtection");
            return !string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase);
        }

        private IActionResult SsoError(string message)
        {
            ViewData["ErrorText"] = message;
            return View("SsoError");
        }
    }
}
