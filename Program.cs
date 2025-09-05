using Microsoft.Playwright;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<JiraProvisionService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapPost("/provision", async (HttpContext ctx, JiraProvisionService svc) =>
{
    try
    {
        var form = await ctx.Request.ReadFormAsync();
        var baseUrl = form["baseUrl"].ToString();
        var username = form["username"].ToString();
        var password = form["password"].ToString();
        var projectKey = form["projectKey"].ToString();
        var projectName = form["projectName"].ToString();

        if (string.IsNullOrWhiteSpace(baseUrl)) baseUrl = "http://localhost:8080";
        if (string.IsNullOrWhiteSpace(username)) username = "admin";
        if (string.IsNullOrWhiteSpace(password)) password = "admin";

        if (!Regex.IsMatch(projectKey ?? string.Empty, @"^[A-Z][A-Z0-9]{1,9}$"))
            return Results.BadRequest("Project Key yalnızca BÜYÜK HARF ve RAKAMLAR (2–10, harfle başlar)");
        if (string.IsNullOrWhiteSpace(projectName))
            return Results.BadRequest("Project Name boş olamaz");

        int its = int.Parse(form["its"].ToString());
        int itss = int.Parse(form["itss"].ToString());
        int wf = int.Parse(form["wf"].ToString());

        var logs = new StringBuilder();
        void Log(string m) { logs.AppendLine(m); }

        var project = await svc.CreateProjectAsync(baseUrl, username, password, projectKey, projectName, Log);
        if (project == null)
        {
            return Results.Content($"<pre>{WebUtility.HtmlEncode(logs.ToString())}</pre>", "text/html");
        }

        var ok = await svc.ProvisionProjectAsync(baseUrl, username, password, project.Key!, project.Id!, its, itss, wf, Log);

        var result = ok ? "🎉 İşlem başarılı" : "⚠️ İşlem başarısız";
        logs.AppendLine(result);
        return Results.Content($"<pre>{WebUtility.HtmlEncode(logs.ToString())}</pre>", "text/html");
    }
    catch (Exception ex)
    {
        return Results.Content($"<pre>Hata: {WebUtility.HtmlEncode(ex.ToString())}</pre>", "text/html");
    }
});

app.Run();

public class JiraProvisionService
{
    public async Task<ProjectInfo?> CreateProjectAsync(string baseUrl, string userName, string password,
                                                       string projectKey, string projectName, Action<string>? log = null)
    {
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };

        var authToken = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{userName}:{password}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", authToken);

        var payload = new
        {
            key = projectKey,
            name = projectName,
            projectTypeKey = "software",
            description = "Created via REST API",
            lead = userName,
            assigneeType = "PROJECT_LEAD"
        };

        var json = JsonSerializer.Serialize(payload);
        var resp = await client.PostAsync("/rest/api/2/project", new StringContent(json, Encoding.UTF8, "application/json"));
        var body = await resp.Content.ReadAsStringAsync();
        log?.Invoke($"[CreateProject] {(int)resp.StatusCode} {resp.StatusCode}");

        if (resp.StatusCode == HttpStatusCode.Created)
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                try
                {
                    var dto = JsonSerializer.Deserialize<ProjectDto>(body);
                    if (dto != null) return new ProjectInfo { Id = dto.Id, Key = dto.Key, Name = dto.Name };
                }
                catch { }
            }
            return await GetProjectAsync(baseUrl, userName, password, projectKey, log);
        }

        log?.Invoke(FormatJiraError(body));
        return null;
    }

    private static string FormatJiraError(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "Bilinmeyen hata.";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var sb = new StringBuilder();

            if (doc.RootElement.TryGetProperty("errorMessages", out var arr) && arr.ValueKind == JsonValueKind.Array)
                foreach (var x in arr.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String) sb.AppendLine("• " + x.GetString());

            if (doc.RootElement.TryGetProperty("errors", out var obj) && obj.ValueKind == JsonValueKind.Object)
                foreach (var p in obj.EnumerateObject())
                    sb.AppendLine($"• {p.Name}: {p.Value.GetString()}");

            var msg = sb.ToString().Trim();
            return string.IsNullOrEmpty(msg) ? body : msg;
        }
        catch { return body; }
    }

    private static async Task<ProjectInfo?> GetProjectAsync(string baseUrl, string userName, string password, string projectKey, Action<string>? log)
    {
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(baseUrl) };

        var authToken = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{userName}:{password}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", authToken);

        var resp = await client.GetAsync($"/rest/api/2/project/{projectKey}");
        var body = await resp.Content.ReadAsStringAsync();

        if (resp.StatusCode == HttpStatusCode.OK)
        {
            var dto = JsonSerializer.Deserialize<ProjectDto>(body);
            if (dto != null) return new ProjectInfo { Id = dto.Id, Key = dto.Key, Name = dto.Name };
        }
        else if (resp.StatusCode != HttpStatusCode.NotFound)
        {
            log?.Invoke($"[GetProject] {resp.StatusCode}: {body}");
        }
        return null;
    }

    public async Task<bool> ProvisionProjectAsync(
        string baseUrl, string userName, string password, string projectKey, string projectId,
        int targetITSId, int targetITSSId, int targetWFId, Action<string>? log = null)
    {
        using var playwright = await Playwright.CreateAsync();
        var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = false,
        });
        var page = await browser.NewPageAsync();

        try
        {
            log?.Invoke("Tarayıcı açıldı. Giriş sayfasına gidiliyor...");
            await page.GotoAsync($"{baseUrl}/login.jsp");
            await page.FillAsync("#login-form-username", userName);
            await page.FillAsync("#login-form-password", password);
            await page.ClickAsync("#login-form-submit");
            await SafeWaitForLoad(page);

            await page.GotoAsync($"{baseUrl}/secure/admin/ViewCustomFields.jspa");
            await SafeWaitForLoad(page);
            await TryHandleAdminAccessAsync(page, password, userName);

            var oldITSId = await GetIssueTypeSchemeIdFromProject(page, baseUrl, projectKey, projectId, password, userName, log);
            var oldITSSId = await GetIssueTypeScreenSchemeIdFromProject(page, baseUrl, projectKey, projectId, password, userName, log);
            var oldWFId = await GetWorkflowSchemeId(baseUrl, userName, password, projectKey, log);

            log?.Invoke($"OLD -> ITS:{oldITSId ?? "-"} | ITSS:{oldITSSId ?? "-"} | WF:{oldWFId ?? "-"}");

            await SetIssueTypeSchemeByIdAsync(page, baseUrl, projectId, targetITSId, password, userName);
            await SetWorkflowSchemeByIdAsync(page, baseUrl, projectId, targetWFId, password, userName);
            await SetScreenSchemeByIdAsync(page, baseUrl, projectId, targetITSSId, password, userName);

            var itsAfter = await GetIssueTypeSchemeIdFromProject(page, baseUrl, projectKey, projectId, password, userName, log);
            var itssAfter = await GetIssueTypeScreenSchemeIdFromProject(page, baseUrl, projectKey, projectId, password, userName, log);
            var wfAfter = await GetWorkflowSchemeId(baseUrl, userName, password, projectKey, log);
            log?.Invoke($"AFTER -> ITS:{itsAfter ?? "-"} | ITSS:{itssAfter ?? "-"} | WF:{wfAfter ?? "-"}");

            using var http = MakeClient(baseUrl, userName, password);
            await TryDeleteIssueTypeScheme(http, page, baseUrl, oldITSId, password, userName, log);
            await TryDeleteIssueTypeScreenSchemeById(page, baseUrl, oldITSSId, password, userName, log);
            await TryDeleteWorkflowScheme(http, page, baseUrl, oldWFId, password, userName, log);

            await browser.CloseAsync();
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke($"Hata: {ex.Message}");
            try { await browser.CloseAsync(); } catch { }
            return false;
        }
    }

    static async Task<string?> GetIssueTypeSchemeIdFromProject(IPage page, string baseUrl, string projectKey, string projectId, string password, string? userName, Action<string>? log)
    {
        await page.GotoAsync($"{baseUrl}/secure/admin/SelectIssueTypeSchemeForProject!default.jspa?projectId={projectId}",
        new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await TryHandleAdminAccessAsync(page, password, userName);

        var id = await ReadSelectedSchemeId(page, "#schemeId_select, #schemeId");
        log?.Invoke($"[ITS] Selected Issue Type Scheme ID: {id ?? "-"}");
        return id;
    }

    static async Task<string?> GetIssueTypeScreenSchemeIdFromProject(IPage page, string baseUrl, string projectKey, string projectId, string password, string? userName, Action<string>? log)
    {
        await page.GotoAsync($"{baseUrl}/secure/project/SelectIssueTypeScreenScheme!default.jspa?projectId={projectId}",
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await TryHandleAdminAccessAsync(page, password, userName);

        var id = await ReadSelectedSchemeId(page, "#schemeId_select, #schemeId");
        log?.Invoke($"[ITSS] Selected Issue Type Screen Scheme ID: {id ?? "-"}");
        return id;
    }

    static async Task<string?> GetWorkflowSchemeId(string baseUrl, string user, string pass, string projectKey, Action<string>? log)
    {
        using var http = MakeClient(baseUrl, user, pass);
        var r = await http.GetAsync($"/rest/api/2/project/{projectKey}/workflowscheme");
        var body = await r.Content.ReadAsStringAsync();
        if (!r.IsSuccessStatusCode) { log?.Invoke(body); return null; }

        using var doc = JsonDocument.Parse(body);
        string? id = null;
        if (doc.RootElement.TryGetProperty("id", out var v))
        {
            id = v.ValueKind == JsonValueKind.String ? v.GetString()
               : v.ValueKind == JsonValueKind.Number ? v.GetInt64().ToString()
               : null;
        }
        log?.Invoke($"[WF] Workflow Scheme ID: {id ?? "-"}");
        return id;
    }

    static async Task<string?> ReadSelectedSchemeId(IPage page, string selectCss)
    {
        try
        {
            var selected = page.Locator($"{selectCss} option[selected]");
            if (await selected.CountAsync() > 0)
            {
                var id = await selected.First.GetAttributeAsync("value");
                return id;
            }

            var val = await page.Locator(selectCss).InputValueAsync();
            return string.IsNullOrWhiteSpace(val) ? null : val;
        }
        catch
        {
            return null;
        }
    }

    public static async Task SetIssueTypeSchemeByIdAsync(
        IPage page, string baseUrl, string projectId, int schemeId, string password, string userName)
    {
        await page.GotoAsync($"{baseUrl}/secure/admin/SelectIssueTypeSchemeForProject!default.jspa?projectId={projectId}",
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await TryHandleAdminAccessAsync(page, password, userName);

        var chooseExistingRadio = page.Locator("#createType_chooseScheme");
        if (await chooseExistingRadio.CountAsync() > 0)
        {
            await chooseExistingRadio.CheckAsync();
            await page.Locator("#chooseScheme").WaitForAsync(new() { State = WaitForSelectorState.Visible, Timeout = 5000 });
        }

        await page.SelectOptionAsync("#schemeId_select, #schemeId", new[] {
            new SelectOptionValue { Value = schemeId.ToString() }
        });

        var okButton = page.Locator("#ok_submit");
        if (await okButton.CountAsync() > 0)
            await okButton.ClickAsync();
        else
            await page.ClickAsync("input[type='submit'], button[type='submit']");
    }

    public static async Task SetWorkflowSchemeByIdAsync(
        IPage page, string baseUrl, string projectId, int schemeId, string password, string userName)
    {
        await page.GotoAsync($"{baseUrl}/secure/admin/SelectProjectWorkflowScheme!default.jspa?projectId={projectId}");
        await TryHandleAdminAccessAsync(page, password, userName);

        await page.WaitForSelectorAsync("#schemeId_select, #schemeId");
        await page.SelectOptionAsync("#schemeId_select, #schemeId", new SelectOptionValue { Value = schemeId.ToString() });

        await page.ClickAsync("#associate_submit, input#associate_submit");

        var confirmButton = page.Locator("#workflow-mapping-submit");
        if (await confirmButton.CountAsync() > 0)
            await confirmButton.ClickAsync();
    }

    public static async Task SetScreenSchemeByIdAsync(
        IPage page, string baseUrl, string projectId, int schemeId, string password, string userName)
    {
        await page.GotoAsync($"{baseUrl}/secure/project/SelectIssueTypeScreenScheme!default.jspa?projectId={projectId}",
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await TryHandleAdminAccessAsync(page, password, userName);

        await page.WaitForSelectorAsync("#schemeId_select, #schemeId");
        await page.SelectOptionAsync("#schemeId_select, #schemeId", new SelectOptionValue { Value = schemeId.ToString() });

        await page.ClickAsync("#associate_submit, input#associate_submit");
    }

    static async Task TryDeleteIssueTypeScheme(HttpClient http, IPage page, string baseUrl, string? schemeId, string password, string userName, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(schemeId)) return;

        var (name, usage) = await GetSchemeMetaFromAdminList(
            page, $"{baseUrl}/secure/admin/ViewIssueTypeSchemes.jspa", schemeId, password, userName, log);

        if (!string.IsNullOrEmpty(name))
            log?.Invoke($"[ITS] Candidate delete: id={schemeId}, name={name}, usage={usage}");

        if (!string.IsNullOrEmpty(name) && name.StartsWith("Default", StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke($"⛔ ITS default şema, silinmez: {name}");
            return;
        }
        if (usage > 0)
        {
            log?.Invoke($"⛔ ITS {schemeId} hâlâ {usage} projede kullanılıyor.");
            return;
        }

        var resp = await http.DeleteAsync($"/rest/api/2/issuetypescheme/{schemeId}");
        log?.Invoke($"DELETE ITS {schemeId} -> {(int)resp.StatusCode} {resp.StatusCode}");
        if (!resp.IsSuccessStatusCode)
            log?.Invoke(await resp.Content.ReadAsStringAsync());
    }

    static async Task TryDeleteIssueTypeScreenSchemeById(IPage page, string baseUrl, string? schemeId, string password, string userName, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(schemeId)) return;

        var (name, usage) = await GetSchemeMetaFromAdminList(page, $"{baseUrl}/secure/admin/ViewIssueTypeScreenSchemes.jspa", schemeId, password, userName, log);
        if (!string.IsNullOrEmpty(name))
            log?.Invoke($"[ITSS] Candidate delete: id={schemeId}, name={name}, usage={usage}");
        if (!string.IsNullOrEmpty(name) && name.StartsWith("Default", StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke($"⛔ ITSS default şema, silinmez: {name}");
            return;
        }
        if (usage > 0)
        {
            log?.Invoke($"⛔ ITSS {schemeId} hâlâ {usage} projede kullanılıyor.");
            return;
        }

        await page.GotoAsync($"{baseUrl}/secure/admin/ViewDeleteIssueTypeScreenScheme.jspa?id={schemeId}",
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await TryHandleAdminAccessAsync(page, password, userName);

        if (await page.Locator("#delete_submit").CountAsync() > 0)
        {
            await page.ClickAsync("#delete_submit");
            await SafeWaitForLoad(page);
            log?.Invoke($"DELETE ITSS {schemeId} -> OK");
            return;
        }

        await page.GotoAsync($"{baseUrl}/secure/admin/DeleteOptionScheme!default.jspa?fieldId=&schemeId={schemeId}",
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await TryHandleAdminAccessAsync(page, password, userName);

        if (await page.Locator("#delete_submit").CountAsync() > 0)
        {
            await page.ClickAsync("#delete_submit");
            await SafeWaitForLoad(page);
            log?.Invoke($"DELETE ITSS {schemeId} -> OK (alt path)");
        }
        else
        {
            log?.Invoke($"DELETE ITSS {schemeId} -> Delete butonu bulunamadı.");
        }
    }

    static async Task TryDeleteWorkflowScheme(HttpClient http, IPage page, string baseUrl, string? schemeId, string password, string userName, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(schemeId) || schemeId == "0" || schemeId.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke("WF silme atlandı: id boş/null/0");
            return;
        }

        var (name, usage) = await GetSchemeMetaFromAdminList(
            page, $"{baseUrl}/secure/admin/ViewWorkflowSchemes.jspa", schemeId, password, userName, log);

        if (!string.IsNullOrEmpty(name))
            log?.Invoke($"[WF] Candidate delete: id={schemeId}, name={name}, usage={usage}");

        if (!string.IsNullOrEmpty(name) && name.StartsWith("Default", StringComparison.OrdinalIgnoreCase))
        {
            log?.Invoke($"⛔ WF default şema, silinmez: {name}");
            return;
        }
        if (usage > 0)
        {
            log?.Invoke($"⛔ WF {schemeId} hâlâ {usage} projede kullanılıyor.");
            return;
        }

        var resp = await http.DeleteAsync($"/rest/api/2/workflowscheme/{schemeId}");
        log?.Invoke($"DELETE WF {schemeId} -> {(int)resp.StatusCode} {resp.StatusCode}");
        if (!resp.IsSuccessStatusCode)
            log?.Invoke(await resp.Content.ReadAsStringAsync());
    }

    static async Task<(string? name, int usage)> GetSchemeMetaFromAdminList(IPage page, string listUrl, string schemeId, string password, string? userName, Action<string>? log)
    {
        await page.GotoAsync(listUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await TryHandleAdminAccessAsync(page, password, userName);

        var row = page.Locator($"//table//tbody//tr[.//a[contains(@href,'id={schemeId}')]]");
        if (await row.CountAsync() == 0)
            return (null, 0);

        string? name = null;
        try { name = (await row.Locator("td.cell-type-key strong").InnerTextAsync()).Trim(); } catch { }

        int usage = 0;
        try { usage = await row.Locator("td:nth-child(2) li").CountAsync(); } catch { }

        return (name, usage);
    }

    private static async Task SafeWaitForLoad(IPage page, int timeoutMs = 10000)
    {
        try
        {
            await page.WaitForLoadStateAsync(LoadState.Load, new PageWaitForLoadStateOptions { Timeout = timeoutMs });
            try
            {
                await page.WaitForLoadStateAsync(LoadState.NetworkIdle, new PageWaitForLoadStateOptions { Timeout = 3000 });
            }
            catch (TimeoutException) { }
        }
        catch (TimeoutException)
        {
            // ignore
        }
    }

    static async Task<bool> TryHandleAdminAccessAsync(IPage page, string password, string? username = null)
    {
        bool looksLikeAdminAccess =
            page.Url.Contains("WebSudoAuthenticate", StringComparison.OrdinalIgnoreCase)
            || await page.GetByText("Administrator Access").CountAsync() > 0
            || ((await page.GetByRole(AriaRole.Button, new() { Name = "Confirm" }).CountAsync()) > 0
                && (await page.Locator("input[type='password']").CountAsync() > 0))
            || (await page.QuerySelectorAsync("#login-form-authenticatePassword")) != null;

        if (!looksLikeAdminAccess)
            return false;

        try
        {
            var userInput = page.GetByLabel("Username");
            if (username != null && await userInput.CountAsync() > 0)
                await userInput.FillAsync(username);
        }
        catch { }

        try
        {
            await page.GetByLabel("Password").FillAsync(password);
        }
        catch
        {
            var pwField = page.Locator("#login-form-authenticatePassword, #websudo-password, input[name='webSudoPassword'], input[name='password'], input[type='password']");
            await pwField.First.FillAsync(password);
        }

        var confirm = page.GetByRole(AriaRole.Button, new() { Name = "Confirm" });
        if (await confirm.CountAsync() == 0)
            confirm = page.Locator("#websudo-submit, #login-form-submit, input[type='submit'][value='Confirm'], .aui-button:has-text('Confirm')");

        await Task.WhenAll(
            page.WaitForLoadStateAsync(LoadState.Load),
            confirm.First.ClickAsync()
        );

        return true;
    }

    private static HttpClient MakeClient(string baseUrl, string user, string pass)
    {
        var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
        var token = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{user}:{pass}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
        return client;
    }

    private class ProjectDto
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("key")] public string? Key { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

    public class ProjectInfo
    {
        public string? Id { get; set; }
        public string? Key { get; set; }
        public string? Name { get; set; }
    }
}


