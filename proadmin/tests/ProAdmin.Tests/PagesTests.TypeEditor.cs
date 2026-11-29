using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ProAdmin.Infrastructure;
using ProAdmin.Settings;
using ProAdmin.Types;

namespace ProAdmin.Tests;

/// <summary>Редактор типов: страница, отрисованная по ветке dev, и то, что браузер отправит из неё обратно.</summary>
public sealed partial class PagesTests
{
    private static readonly string IcoInBranch = Convert.ToBase64String(new byte[] { 0, 0, 1, 0, 1, 0 });

    [Theory]
    [InlineData("type", "doc", "Form.Attributes[0].Title")]
    [InlineData("state", "draft", "Form.IsCompletionState")]
    [InlineData("machine", "Task", "Form.Transitions[0].From")]
    public async Task TypeEditorShowsTheFormOfItsKind(string kind, string name, string ownField)
    {
        using var app = TypeEditorApp(new());
        using var client = TypeEditorClient(app);

        var form = BrowserForm(await client.GetStringAsync($"/Types/Edit?kind={kind}&name={name}"));

        Assert.Contains(form, f => f.Key == ownField);
        Assert.Equal(kind == "type", form.Any(f => f.Key.StartsWith("Form.Attributes", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task MachineFormDoesNotRewriteStatesThatAreNotInTheBranch()
    {
        var commits = new List<JsonElement>();
        using var app = TypeEditorApp(commits, brokenMachine: true);
        using var client = TypeEditorClient(app);
        const string page = "/Types/Edit?kind=machine&name=Task";

        var form = BrowserForm(await client.GetStringAsync(page));

        // «old» удалено, «lost» в states/ нет: без своих вариантов в списке браузер молча отправил бы первый.
        Assert.Equal(new[] { "draft", "lost" }, form.Where(f => f.Key.EndsWith(".From", StringComparison.Ordinal)).Select(f => f.Value));
        Assert.Equal(new[] { "old", "draft" }, form.Where(f => f.Key.EndsWith(".To", StringComparison.Ordinal)).Select(f => f.Value));

        using var saved = await client.PostAsync(page, new FormUrlEncodedContent(form));
        var answer = await Text(saved);
        Assert.Contains("состояние «old» не описано", answer);
        Assert.Contains("состояние «lost» не описано", answer);
        Assert.Empty(commits);
    }

    [Fact]
    public async Task RemovedTransitionDoesNotComeBackAfterAFailedSave()
    {
        var commits = new List<JsonElement>();
        using var app = TypeEditorApp(commits);
        using var client = TypeEditorClient(app);
        const string page = "/Types/Edit?kind=machine&name=Task";
        static IEnumerable<KeyValuePair<string, string>> With(IEnumerable<KeyValuePair<string, string>> form, string field, string value) =>
            form.Select(f => f.Key == field ? KeyValuePair.Create(field, value) : f);

        // «Убрать» отправляет строку с пустым «Из»; пустой заголовок не даёт сохранить, и форма показывается снова.
        var removed = With(With(BrowserForm(await client.GetStringAsync(page)), "Form.Transitions[0].From", ""), "Form.Title", "").ToList();
        using var failed = await client.PostAsync(page, new FormUrlEncodedContent(removed));
        var again = BrowserForm(await failed.Content.ReadAsStringAsync());
        Assert.DoesNotContain(again, f => f.Key.EndsWith(".From", StringComparison.Ordinal));

        using var saved = await client.PostAsync(page, new FormUrlEncodedContent(With(again, "Form.Title", "Task")));
        Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
        var action = Assert.Single(Assert.Single(commits).GetProperty("actions").EnumerateArray());
        Assert.DoesNotContain(TypesSnapshot.NoState, action.GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("type", "doc")]
    [InlineData("state", "draft")]
    public async Task IconUploadIsReachableFromTheKeyboard(string kind, string name)
    {
        using var app = TypeEditorApp(new());
        using var client = TypeEditorClient(app);

        var html = WebUtility.HtmlDecode(await client.GetStringAsync($"/Types/Edit?kind={kind}&name={name}"));

        // Кнопка получает фокус, а label со скрытым полем выбора файла - нет.
        Assert.Matches("<button type=\"button\"[^>]*data-icon-upload[^>]*>Загрузить с диска</button>", html);
    }

    [Fact]
    public async Task TypeEditorAcceptsIconsOfTheBranchAndChecksNewOnes()
    {
        var commits = new List<JsonElement>();
        using var app = TypeEditorApp(commits);
        using var client = TypeEditorClient(app);
        const string page = "/Types/Edit?kind=type&name=doc";
        var html = await client.GetStringAsync(page);

        Task<HttpResponseMessage> SaveWithIcon(string icon) => client.PostAsync(page, new FormUrlEncodedContent(
            BrowserForm(html).Select(f => f.Key == "Form.Icon" ? KeyValuePair.Create(f.Key, icon) : f)));

        using var foreign = await SaveWithIcon(Convert.ToBase64String(new byte[] { 0, 0, 1, 0, 2, 0 }));
        Assert.Contains("Иконка - SVG или PNG.", await Text(foreign));
        Assert.Empty(commits);

        // ICO уже стоит у другого типа ветки, галерея его предлагает - значит, сохранить его можно.
        using var reused = await SaveWithIcon(IcoInBranch);
        Assert.DoesNotContain("Иконка - SVG или PNG.", await Text(reused));
        Assert.Equal(HttpStatusCode.Redirect, reused.StatusCode);
        var action = Assert.Single(Assert.Single(commits).GetProperty("actions").EnumerateArray());
        Assert.Contains($"\"icon\": \"{IcoInBranch}\"", action.GetProperty("content").GetString());
    }

    private static byte[] TypeEditorRepositoryZip(bool brokenMachine)
    {
        var repo = new TypesSnapshot();
        repo.Config.Version = "1.0.0";
        repo.States["draft"] = new StateDoc { Name = "draft", Title = "Черновик" };
        repo.States["old"] = new StateDoc { Name = "old", Title = "Старое", IsDeleted = true };
        var machine = new MachineDoc { Title = "Task", States = { new MachineStateDoc { State = "draft" } } };
        if (brokenMachine)
        {
            machine.States[0].Transitions.Add(new TransitionDoc { To = "old", DisplayName = "В архив" });
            machine.States.Add(new MachineStateDoc { State = "lost", Transitions = { new TransitionDoc { To = "draft" } } });
        }
        repo.Machines.Add(machine);
        repo.Types["doc"] = new TypeDoc { Name = "doc", Title = "Документ", Sort = 1, Attributes = { new AttributeDoc { Name = "code", Title = "Код" } } };
        repo.Types["scan"] = new TypeDoc { Name = "scan", Title = "Скан", Sort = 2, Icon = IcoInBranch };

        using var zip = new MemoryStream();
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in repo.Render())
            {
                using var writer = new StreamWriter(archive.CreateEntry("types-dev/" + path).Open());
                writer.Write(text);
            }
        return zip.ToArray();
    }

    private WebApplicationFactory<Program> TypeEditorApp(List<JsonElement> commits, bool brokenMachine = false)
    {
        var dataSubdirectory = $"type-editor-{Guid.NewGuid():N}";
        return _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<AppOptions>(options =>
                options.DataDirectory = Path.Combine(options.DataDirectory, dataSubdirectory));
            services.AddHttpClient("gitlab").ConfigurePrimaryHttpMessageHandler(() => new EditorGitLabHandler(async request =>
            {
                var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
                if (path.EndsWith("/repository/commits"))
                {
                    commits.Add(await request.Content!.ReadFromJsonAsync<JsonElement>());
                    return GitLabAnswer("{\"short_id\":\"987abc\"}");
                }
                if (path.EndsWith("/repository/archive.zip"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(TypeEditorRepositoryZip(brokenMachine)) };
                if (path.EndsWith("/repository/branches"))
                    return GitLabAnswer("[]");
                if (path.Contains("/members/all/"))
                    return GitLabAnswer("{\"access_level\":30}");
                if (path.EndsWith("/groups/pilot-config"))
                    return GitLabAnswer("{\"id\":1}");
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }));
        }));
    }

    private HttpClient TypeEditorClient(WebApplicationFactory<Program> app)
    {
        var client = ClientFor(app, _factory.NewSession(withGitLab: true, services: app.Services));
        var store = app.Services.GetRequiredService<SettingsStore>();
        var settings = store.Current;
        settings.TypesGitLabProjectUrl = Unreachable + "/pilot-config/types";
        store.Save(settings);
        return client;
    }

    /// <summary>Поля формы редактора так, как их отправит браузер без правок: в списке без отмеченного варианта - первый.</summary>
    private static List<KeyValuePair<string, string>> BrowserForm(string html)
    {
        var withoutTemplates = Regex.Replace(html, "<template.*?</template>", "", RegexOptions.Singleline);
        var form = Regex.Match(withoutTemplates, "<form[^>]*id=\"edit-form\"[^>]*>(.*?)</form>", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(form);

        static string? Attribute(string tag, string name) =>
            Regex.Match(tag, $"\\s{name}=\"([^\"]*)\"") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;

        var fields = new List<KeyValuePair<string, string>>();
        foreach (Match m in Regex.Matches(form, "(<input\\b[^>]*>)|<select\\b([^>]*)>(.*?)</select>|<textarea\\b([^>]*)>(.*?)</textarea>", RegexOptions.Singleline))
        {
            if (m.Groups[1].Success)
            {
                var tag = m.Groups[1].Value;
                var type = Attribute(tag, "type");
                if (Attribute(tag, "name") is not { } name || type is "file" or "submit" || type == "checkbox" && !Regex.IsMatch(tag, "\\schecked\\b"))
                    continue;
                fields.Add(new(name, Attribute(tag, "value") ?? ""));
            }
            else if (m.Groups[2].Success)
            {
                if (Attribute(m.Groups[2].Value, "name") is not { } name)
                    continue;
                var options = Regex.Matches(m.Groups[3].Value, "<option\\b([^>]*)>(.*?)</option>", RegexOptions.Singleline).ToList();
                var chosen = options.FirstOrDefault(o => Regex.IsMatch(o.Groups[1].Value, "\\sselected\\b")) ?? options.FirstOrDefault();
                if (chosen is not null)
                    fields.Add(new(name, Attribute(chosen.Groups[1].Value, "value") ?? WebUtility.HtmlDecode(chosen.Groups[2].Value)));
            }
            else if (Attribute(m.Groups[4].Value, "name") is { } name)
            {
                fields.Add(new(name, WebUtility.HtmlDecode(m.Groups[5].Value)));
            }
        }
        return fields;
    }
}
