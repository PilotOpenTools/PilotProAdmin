using Ascon.Pilot.DataClasses;
using ProAdmin.GitLab;
using ProAdmin.Types;

namespace ProAdmin.Tests;

public class TypesRepoTests
{
    private static readonly Guid Issued = Guid.NewGuid();
    private static readonly Guid Done = Guid.NewGuid();
    private static readonly Guid MachineId = Guid.NewGuid();

    private static DMetadata Build()
    {
        var machine = new MUserStateMachine { Id = MachineId, Title = "Task", StateTransitions = new() };
        machine.StateTransitions[Guid.Empty] = new[] { new MTransition { StateTo = Issued, DisplayName = "Выдать", AvailableForPositionsSource = new[] { "1" } } };
        machine.StateTransitions[Issued] = new[] { new MTransition { StateTo = Done, DisplayName = "Завершить" } };
        machine.StateTransitions[Done] = Array.Empty<MTransition>();

        return new DMetadata
        {
            Version = 7,
            Types =
            {
                new()
                {
                    Id = 1, Name = "task", Title = "Задание", Sort = 0, StateMachineId = MachineId, Children = { 2 },
                    Configuration = "<a>\r\n  <b/>\r\n</a>",
                    Attributes =
                    {
                        new() { Name = "title", Title = "Название", Type = MAttrType.String, DisplaySortOrder = 0 },
                        new() { Name = "state", Title = "Состояние", Type = MAttrType.UserState, DisplaySortOrder = 1,
                            Configuration = $"<UserStateRootNode StateMachineId=\"{MachineId}\" />" },
                    },
                },
                new() { Id = 2, Name = "file", Title = "Файл", Sort = 1, HasFiles = true },
                new() { Id = 3, Name = "old", Title = "Старый", Sort = 2, IsDeleted = true },
            },
            UserStates =
            {
                new() { Id = Issued, Name = "issued", Title = "Выдано", Color = UserStateColors.Color2 },
                new() { Id = Done, Name = "done", Title = "Выполнено", IsCompletionState = true },
            },
            StateMachines = { machine },
        };
    }

    /// <summary>База / файлы / разбор: тот же сервер не требует изменений.</summary>
    private static TypesSnapshot RoundTrip(DMetadata m) =>
        TypesSnapshot.Parse(TypesExport.FromMetadata(m, "1.0.0").Render());

    [Fact]
    public void ExportedRepositoryMatchesItsServer()
    {
        var repo = RoundTrip(Build());
        Assert.Empty(repo.ParseErrors);
        Assert.Equal(new[] { "file", "task" }, repo.Types.Keys);
        Assert.Contains("{{machine:Task}}", repo.Types["task"].Attributes[1].Configuration);
        Assert.Equal("<a>\n  <b/>\n</a>", repo.Types["task"].Configuration);
        Assert.Equal("Task", repo.Types["task"].StateMachine);
        Assert.Equal(TypesSnapshot.NoState, repo.Machines[0].States[0].State);

        var plan = TypesPlanner.Plan(repo, Build());
        Assert.Empty(plan.Errors);
        Assert.Empty(plan.Changes);
    }

    [Fact]
    public void SameRepositoryAppliesToServerWithOtherIds()
    {
        var repo = RoundTrip(Build());

        // Другой сервер: те же имена, другие Id состояний и группы, типа «task» нет.
        var other = Build();
        other.Types.RemoveAll(t => t.Name == "task");
        foreach (var s in other.UserStates)
            s.Id = Guid.NewGuid();
        other.StateMachines.Clear();

        var plan = TypesPlanner.Plan(repo, other);
        Assert.Empty(plan.Errors);
        var task = Assert.Single(other.Types, t => t.Name == "task");
        Assert.Equal(4, task.Id); // max + 1, с учётом удалённого
        var machine = Assert.Single(other.StateMachines);
        Assert.Equal(MachineId, machine.Id); // Id из репозитория свободен - используется он
        Assert.Equal(machine.Id, task.StateMachineId);
        Assert.Contains(machine.Id.ToString(), task.Attributes[1].Configuration);
        Assert.Equal(new[] { 2 }, task.Children);
        var issued = other.UserStates.Single(s => s.Name == "issued").Id;
        Assert.Equal(issued, machine.StateTransitions[Guid.Empty][0].StateTo);
        Assert.Contains(plan.Changes, c => c.Kind == "тип" && c.Action == TypesChangeAction.Create);

        // После записи ветка и сервер совпадают.
        Assert.Empty(TypesPlanner.Plan(RoundTrip(Build()), other).Changes);
    }

    [Fact]
    public void AttributeChangesAreDetailedAndDangerous()
    {
        var repo = RoundTrip(Build());
        var task = repo.Types["task"];
        task.Attributes.RemoveAll(a => a.Name == "title");
        task.Attributes.Add(new AttributeDoc { Name = "due", Title = "Срок", Type = MAttrType.DateTime, DisplaySortOrder = 2 });
        task.Attributes[0].Title = "Статус";

        var server = Build();
        var plan = TypesPlanner.Plan(repo, server);
        var change = Assert.Single(plan.Changes);
        Assert.True(change.Danger);
        Assert.Contains(change.Details, d => d.StartsWith("+ атрибут due"));
        Assert.Contains(change.Details, d => d.StartsWith("− атрибут title"));
        Assert.Contains(change.Details, d => d.StartsWith("~ атрибут state"));
        Assert.Equal(new[] { "state", "due" }, server.Types[0].Attributes.Select(a => a.Name));
        // Конфигурация неизменённого атрибута осталась байт в байт.
        Assert.Equal($"<UserStateRootNode StateMachineId=\"{MachineId}\" />", server.Types[0].Attributes[0].Configuration);
    }

    [Fact]
    public void RevertRestoresTouchedAndTombstonesCreated()
    {
        var repo = RoundTrip(Build());
        repo.Types["task"].Title = "Задача";
        repo.Types["new_type"] = new TypeDoc { Name = "new_type", Title = "Новый", Sort = 3 };
        repo.States["review"] = new StateDoc { Name = "review", Title = "На проверке" };

        var server = Build();
        var plan = TypesPlanner.Plan(repo, server);
        Assert.Empty(plan.Errors);
        Assert.Equal(3, plan.Changes.Count);

        var after = server; // то, что записано
        TypesPlanner.Revert(plan, after);
        Assert.Equal("Задание", after.Types.Single(t => t.Name == "task").Title);
        Assert.True(after.Types.Single(t => t.Name == "new_type").IsDeleted);
        Assert.DoesNotContain(after.UserStates, s => s.Name == "review");
    }

    [Fact]
    public void ValidatorFindsBrokenReferences()
    {
        var repo = RoundTrip(Build());
        repo.Types["task"].Children.Add("missing");
        repo.Types["task"].StateMachine = "Нет такой";
        repo.Machines[0].States[1].Transitions.Add(new TransitionDoc { To = "ghost" });

        var v = TypesValidator.Validate(repo);
        Assert.Equal(3, v.Errors.Count);
        var plan = TypesPlanner.Plan(repo, Build());
        Assert.False(plan.CanApply);
        Assert.Empty(plan.Changes);
    }

    [Fact]
    public void NewTypeUsesAFreeOrder()
    {
        Assert.Equal(0, TypesValidator.NextTypeOrder(Array.Empty<int>()));
        Assert.Equal(8, TypesValidator.NextTypeOrder(new[] { 0, 3, 7 }));
        Assert.Equal(1, TypesValidator.NextTypeOrder(new[] { 0, int.MaxValue }));
    }

    [Fact]
    public void ValidatorReportsTypesSharingAnOrder()
    {
        var repo = RoundTrip(Build());
        repo.Types["file"].Sort = repo.Types["task"].Sort;

        var error = Assert.Single(TypesValidator.Validate(repo).Errors);
        Assert.Equal("Порядок 0 занят несколькими типами: «file», «task».", error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PlanRejectsOrderAlreadyTakenOnlyOnPilot(bool deleted)
    {
        var repo = RoundTrip(Build());
        repo.Types["new_type"] = new TypeDoc { Name = "new_type", Title = "Новый", Sort = 3 };
        var server = Build();
        server.Types.Add(new MType { Id = 4, Name = "local", Title = "Локальный", Sort = 3, IsDeleted = deleted });

        Assert.True(TypesValidator.Validate(repo).Ok);
        var plan = TypesPlanner.Plan(repo, server);
        Assert.False(plan.CanApply);
        Assert.Contains("Порядок 3 занят несколькими типами", Assert.Single(plan.Errors));
    }

    /// <summary>Как на тесте 2026-11-28: «Заметке» добавили дочерний системный Task_Folder, который дочерний сам себе.</summary>
    private static TypesSnapshot WithRemarks(Action<TypesSnapshot>? change = null)
    {
        var repo = RoundTrip(Build());
        void Add(TypeDoc t) => repo.Types[t.Name] = t;
        Add(new TypeDoc { Name = TypesValidator.RemarksRoot, Title = "Папка замечаний", Sort = 10, IsService = true, Children = { "doc_remark", "doc_issue" } });
        Add(new TypeDoc { Name = "doc_remark", Title = "Заметка", Sort = 11, Configuration = "<Configuration ExcludeFromSearch=\"documents\" />" });
        Add(new TypeDoc { Name = "doc_issue", Title = "Замечание", Sort = 12 });
        Add(new TypeDoc { Name = "Task_Folder", Title = "Task Folder", Sort = 13, Kind = TypeKind.System, IsService = true, Children = { "Task_Folder" } });
        Add(new TypeDoc { Name = "projectfolder", Title = "Папка проектов", Sort = 14, Children = { "projectfolder" } });
        change?.Invoke(repo);
        return repo;
    }

    [Fact]
    public void RemarksTreeWithoutLoopsIsValid()
    {
        // Системный тип, дочерний сам себе, вне дерева замечаний и пользовательский тип, дочерний сам себе, - норма.
        Assert.True(TypesValidator.Validate(WithRemarks(r => r.Types["doc_issue"].Children.Add("projectfolder"))).Ok);
    }

    [Fact]
    public void SelfChildSystemTypeUnderRemarksIsAnError()
    {
        var repo = WithRemarks(r => r.Types["doc_remark"].Children.Add("Task_Folder"));

        var error = Assert.Single(TypesValidator.Validate(repo).Errors);
        Assert.StartsWith("Тип «doc_remark»: дочерний тип «Task_Folder» нельзя добавлять", error);
        Assert.Contains("StackOverflow", error);
        Assert.Contains("Task_Folder → Task_Folder", error);
        Assert.False(TypesPlanner.Plan(repo, Build()).CanApply);
    }

    [Fact]
    public void LoopOfTypesExcludedFromRemarksSearchIsAnError()
    {
        var repo = WithRemarks(r =>
        {
            r.Types["a_folder"] = new TypeDoc { Name = "a_folder", Title = "A", Sort = 20, Configuration = "<Configuration ExcludeFromSearch=\"documents,annotations\" />", Children = { "b_folder" } };
            r.Types["b_folder"] = new TypeDoc { Name = "b_folder", Title = "B", Sort = 21, IsService = true, Children = { "a_folder" } };
            r.Types["doc_issue"].Children.Add("a_folder");
        });

        var error = Assert.Single(TypesValidator.Validate(repo).Errors);
        Assert.StartsWith("Тип «doc_issue»: дочерний тип «a_folder» нельзя добавлять", error);
        Assert.Contains("a_folder → b_folder → a_folder", error);
    }

    [Fact]
    public void LoopThroughSearchableTypeEnds()
    {
        // Пользовательский тип в цикле запоминается клиентом - обход останавливается.
        var repo = WithRemarks(r =>
        {
            r.Types["Task_Folder"].Children.Clear();
            r.Types["Task_Folder"].Children.Add("doc_remark");
            r.Types["doc_remark"].Children.Add("Task_Folder");
        });
        Assert.Empty(TypesValidator.Validate(repo).Errors);
    }

    [Theory]
    [InlineData("<Configuration ExcludeFromSearch=\"documents,annotations\" />", true)]
    [InlineData(" <Configuration ExcludeFromSearch=\" documents , annotations \" />", true)]
    [InlineData("<!-- ExcludeFromSearch=\"documents\" --><Configuration ExcludeFromSearch=\"annotations\" />", true)]
    [InlineData("<Configuration><!-- ExcludeFromSearch=\"annotations\" --></Configuration>", false)]
    [InlineData("<Configuration><Inner ExcludeFromSearch=\"annotations\" /></Configuration>", false)]
    [InlineData("<Configuration ExcludeFromSearch=\"Annotations\" />", false)]
    [InlineData("<Configuration ExcludeFromSearch=\"annotations\">", false)]
    [InlineData("", false)]
    [InlineData("<Configuration ExcludeFromSearch=\"annotations\" Machine=\"{{machine:P&ID}}\" />", true)]
    [InlineData("<Configuration ExcludeFromSearch=\"annotations\" Machine=\"{{machine:Согласование \"КД\"}}\" />", true)]
    [InlineData("<Configuration ExcludeFromSearch=\"annotations\"><State>{{state:a<b}}</State></Configuration>", true)]
    public void ExcludeFromSearchIsReadLikeTheClient(string configuration, bool excluded)
    {
        Assert.Equal(excluded, TypesValidator.ExcludeFromSearch(configuration).Contains("annotations"));
    }

    [Fact]
    public void EditorSavesFixOfOneOfTwoExistingLoops()
    {
        var repo = WithRemarks(r =>
        {
            r.Types["doc_remark"].Children.Add("Task_Folder");
            r.Types["Report_Folder"] = new TypeDoc { Name = "Report_Folder", Title = "Папка отчётов", Sort = 30, Kind = TypeKind.System, IsService = true, Children = { "Report_Folder" } };
            r.Types["doc_issue"].Children.Add("Report_Folder");
        });
        var before = TypesValidator.ClientRecursionLoops(repo.Types).ToHashSet();
        Assert.Equal(2, before.Count);

        repo.Types["doc_remark"].Children.Remove("Task_Folder");
        Assert.Empty(TypesValidator.SaveErrors(TypesValidator.Validate(repo), before));

        repo.Types["doc_remark"].Children.Add("projectfolder");
        repo.Types["projectfolder"].IsService = true;
        var error = Assert.Single(TypesValidator.SaveErrors(TypesValidator.Validate(repo), before));
        Assert.StartsWith("Тип «doc_remark»: дочерний тип «projectfolder»", error);
    }

    public static TheoryData<string> CiScenarios() => new() { "ok", "self-child", "excluded-loop", "searchable-loop", "comment-before-root", "commented-attribute", "placeholder-in-config" };

    private static TypesSnapshot CiScenario(string name) => name switch
    {
        "ok" => WithRemarks(r => r.Types["doc_issue"].Children.Add("projectfolder")),
        "self-child" => WithRemarks(r => r.Types["doc_remark"].Children.Add("Task_Folder")),
        "excluded-loop" => WithRemarks(r =>
        {
            r.Types["a_folder"] = new TypeDoc { Name = "a_folder", Title = "A", Sort = 20, Configuration = "<Configuration ExcludeFromSearch=\"documents, annotations\" />", Children = { "b_folder" } };
            r.Types["b_folder"] = new TypeDoc { Name = "b_folder", Title = "B", Sort = 21, IsService = true, Children = { "a_folder" } };
            r.Types["doc_issue"].Children.Add("a_folder");
        }),
        "searchable-loop" => WithRemarks(r =>
        {
            r.Types["Task_Folder"].Children.Clear();
            r.Types["Task_Folder"].Children.Add("doc_remark");
            r.Types["doc_remark"].Children.Add("Task_Folder");
        }),
        "comment-before-root" => WithRemarks(r =>
        {
            r.Types["projectfolder"].Configuration = "<!-- ExcludeFromSearch=\"documents\" --><Configuration ExcludeFromSearch=\"annotations\" />";
            r.Types["doc_issue"].Children.Add("projectfolder");
        }),
        "commented-attribute" => WithRemarks(r =>
        {
            r.Types["projectfolder"].Configuration = "<Configuration><!-- ExcludeFromSearch=\"annotations\" --></Configuration>";
            r.Types["doc_issue"].Children.Add("projectfolder");
        }),
        "placeholder-in-config" => WithRemarks(r =>
        {
            r.Machines.Add(new MachineDoc { Title = "P&ID" });
            r.Types["projectfolder"].Configuration = "<Configuration ExcludeFromSearch=\"annotations\" Machine=\"{{machine:P&ID}}\" />";
            r.Types["doc_issue"].Children.Add("projectfolder");
        }),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    /// <summary>ci/validate.py из шаблона находит те же опасные связи, что и TypesValidator.</summary>
    [Theory]
    [MemberData(nameof(CiScenarios))]
    public void CiValidatorMatchesTypesValidator(string scenario)
    {
        var python = FindPython();
        if (python is null)
        {
            Assert.False(Environment.GetEnvironmentVariable("CI") == "true", "В CI нужен python для проверки ci/validate.py.");
            Assert.Skip("python не найден: проверка ci/validate.py пропущена.");
        }

        var repo = CiScenario(scenario);
        var dir = Directory.CreateTempSubdirectory("types-ci-");
        try
        {
            var files = repo.Render();
            files[TypesCiTemplate.ValidatorFile] = TypesCiTemplate.Validator;
            foreach (var (path, text) in files)
            {
                var full = Path.Combine(dir.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            var psi = new System.Diagnostics.ProcessStartInfo(python, TypesCiTemplate.ValidatorFile)
            {
                WorkingDirectory = dir.FullName, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            using var p = System.Diagnostics.Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            var stderr = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(string.IsNullOrEmpty(stderr), stderr);

            var link = new System.Text.RegularExpressions.Regex("Тип «[^»]+»: (дочерний тип «[^»]+» нельзя добавлять|клиент Pilot)");
            string[] Links(IEnumerable<string> errors) => errors.Select(e => link.Match(e)).Where(m => m.Success).Select(m => m.Value).Order().ToArray();
            var expected = Links(TypesValidator.Validate(repo).Errors);
            var actual = Links(output.Split('\n').Where(l => l.StartsWith("ОШИБКА:")).Select(l => l["ОШИБКА: ".Length..]));
            Assert.Equal(expected, actual);
            Assert.Equal(TypesValidator.Validate(repo).Ok ? 0 : 1, p.ExitCode);
            Assert.Equal(scenario is "self-child" or "excluded-loop" or "comment-before-root" or "placeholder-in-config", expected.Length > 0);
        }
        finally
        {
            dir.Delete(true);
        }
    }

    private static string? FindPython()
    {
        foreach (var name in new[] { "python3", "python" })
        {
            try
            {
                using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(name, "--version")
                    { RedirectStandardOutput = true, RedirectStandardError = true })!;
                p.WaitForExit(10_000);
                if (p.HasExited && p.ExitCode == 0)
                    return name;
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }
        return null;
    }

    [Fact]
    public void DeletingMachineUsedByTypeIsAnError()
    {
        var repo = RoundTrip(Build());
        repo.Machines[0].IsDeleted = true;
        Assert.Contains(TypesValidator.Validate(repo).Errors, e => e.Contains("используют типы: task"));
    }

    [Fact]
    public void PendingCommitsSkipCherryPicked()
    {
        var a = new GitLabCommit { Id = new string('a', 40), Title = "KTN-1: типы" };
        var picked = new GitLabCommit { Id = new string('c', 40), Message = TypesRepository.PickMessage(a) };
        Assert.Equal(new[] { a.Id }, TypesRepository.PickedFrom(picked.Message));
        Assert.True(TypesRepository.IsServiceCommit(new GitLabCommit { Title = TypesRepository.ReleaseCommitPrefix + "1.2.0: config.json" }));

        // Повторный перенос main / release: пометки накапливаются.
        var twice = TypesRepository.PickMessage(new GitLabCommit { Id = picked.Id, Message = picked.Message });
        Assert.Equal(new[] { a.Id, picked.Id }, TypesRepository.PickedFrom(twice));
    }

    [Fact]
    public void DiffActionsKeepExistingFilePaths()
    {
        var files = TypesExport.FromMetadata(Build(), "1.0.0").Render();
        var text = files["types/task.json"];
        files.Remove("types/task.json");
        files["types/Task-renamed.json"] = text; // файл назван не по имени типа
        var repo = TypesSnapshot.Parse(files);

        var server = TypesExport.FromMetadata(Build());
        server.Types["task"].Title = "Задача";
        var actions = TypesRepository.DiffActions(repo, server, includeDeletes: false);
        var action = Assert.Single(actions);
        Assert.Equal("types/Task-renamed.json", action.FilePath);
        Assert.Equal("update", action.Action);
    }
}
