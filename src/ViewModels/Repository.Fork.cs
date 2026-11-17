using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SourceGit.ViewModels
{
    /// <summary>
    ///     What this fork adds to a repository. Repository.cs is one of upstream's busiest
    ///     files; staying out of it removes a whole class of rebase conflicts.
    /// </summary>
    public partial class Repository
    {
        /// <summary>
        ///     The live pull request on each branch, by branch name, or an empty map.
        ///
        ///     Asked for by the badges themselves rather than pushed by a refresh: the cache
        ///     underneath coalesces callers, so two hundred branches asking at once still
        ///     make one request per remote, and nothing has to be wired into upstream's
        ///     reload.
        ///
        ///     Only live ones are indexed. A branch outlives its merged pull requests, and a
        ///     badge lit for a request closed a year ago would say nothing useful.
        /// </summary>
        public async Task<Dictionary<string, Models.PullRequest>> GetPullRequestsAsync(CancellationToken cancel)
        {
            if (!Preferences.Instance.ShowPullRequestIndicator)
                return EMPTY;

            var forges = ResolveForges();
            if (forges.Count == 0)
                return EMPTY;

            // Which repositories our branches could possibly live in. A pull request whose
            // source branch sits somewhere else is somebody else's, however alike the names.
            var ours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (_, repo) in forges)
                ours.Add(repo.FullName);

            var byBranch = new Dictionary<string, Models.PullRequest>();

            // Every remote is asked, not just the first: someone working on a fork opens
            // their requests against the upstream repository, so that is where they are.
            foreach (var (account, repo) in forges)
            {
                var cached = await Models.PullRequestService.ListAsync(account, repo, cancel).ConfigureAwait(false);
                if (!cached.IsOk)
                    continue;

                foreach (var pr in cached.Result.Value)
                {
                    if (!pr.IsLive || string.IsNullOrEmpty(pr.SourceBranch))
                        continue;

                    if (!string.IsNullOrEmpty(pr.SourceRepository) && !ours.Contains(pr.SourceRepository))
                        continue;

                    // A branch can carry more than one open request over its life; the newest
                    // is the one anybody means.
                    if (!byBranch.TryGetValue(pr.SourceBranch, out var held) || pr.CreatedAt > held.CreatedAt)
                        byBranch[pr.SourceBranch] = pr;
                }
            }

            return byBranch;
        }

        /// <summary>
        ///     Every live pull request this repository's forges know about, newest first.
        ///
        ///     Unlike the map the branch marks use, this is not narrowed to branches that
        ///     exist here: a list of the repository's requests is about the repository, and a
        ///     request whose branch was never fetched still belongs on it.
        /// </summary>
        public async Task<List<Models.PullRequest>> GetPullRequestListAsync(CancellationToken cancel)
        {
            var found = new List<Models.PullRequest>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (account, repo) in ResolveForges())
            {
                var cached = await Models.PullRequestService.ListAsync(account, repo, cancel).ConfigureAwait(false);
                if (!cached.IsOk)
                    continue;

                foreach (var pr in cached.Result.Value)
                {
                    // Two remotes can point at the same repository under different names, and
                    // the address is the one thing a request cannot share with another.
                    if (pr.IsLive && seen.Add(pr.Url.Length > 0 ? pr.Url : $"{pr.Kind}|{pr.Id}"))
                        found.Add(pr);
                }
            }

            found.Sort((a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
            return found;
        }

        /// <summary>
        ///     Who this repository's tokens say we are, one identity per forge — or an empty
        ///     list when no forge can tell, in which case "mine" has nothing to mean and the
        ///     filter says so rather than quietly showing nothing.
        /// </summary>
        public async Task<List<Models.ForgeUser>> GetForgeIdentitiesAsync(CancellationToken cancel)
        {
            var found = new List<Models.ForgeUser>();

            foreach (var (account, _) in ResolveForges())
            {
                var cached = await Models.ForgeIdentityService.WhoAmIAsync(account, cancel).ConfigureAwait(false);
                if (cached.IsOk && cached.Result.Value != null)
                    found.Add(cached.Result.Value);
            }

            // Always added, and last: a forge that answered is more precise, but git's own
            // idea of who we are is the one that never fails.
            var local = await GetGitIdentityAsync().ConfigureAwait(false);
            if (local != null)
                found.Add(local);

            return found;
        }

        /// <summary>
        ///     Who git thinks we are here.
        ///
        ///     Worth as much as anything a forge could say and it costs no call: on Azure
        ///     DevOps a request is filed under the author's work address, which is exactly
        ///     what user.email holds. It is also the only answer left when the forge cannot
        ///     give one — an Azure DevOps Server on premises, a Bitbucket Data Center.
        /// </summary>
        public async Task<Models.ForgeUser> GetGitIdentityAsync()
        {
            var email = await new Commands.Config(FullPath).GetAsync("user.email").ConfigureAwait(false);
            var name = await new Commands.Config(FullPath).GetAsync("user.name").ConfigureAwait(false);

            return string.IsNullOrWhiteSpace(email) && string.IsNullOrWhiteSpace(name)
                ? null
                : new Models.ForgeUser(string.Empty, name ?? string.Empty, email ?? string.Empty);
        }

        /// <summary>
        ///     True when at least one configured account covers this repository. What decides
        ///     whether the pull request section appears at all: no account, no section, rather
        ///     than an empty one asking to be ignored.
        /// </summary>
        /// <summary>
        ///     What stands in the way of one pull request, asked of whichever account covers
        ///     the repository it came from.
        ///
        ///     Called when a card opens, never while drawing a list: on most forges this is
        ///     one request for one request, and a list of seventy would be seventy of them.
        /// </summary>
        public async Task<Models.PullRequestChecks> GetPullRequestChecksAsync(
            Models.PullRequest pr,
            CancellationToken cancel)
        {
            if (pr == null)
                return Models.PullRequestChecks.None;

            foreach (var (account, repo) in ResolveForges())
            {
                if (account.Kind != pr.Kind)
                    continue;

                // A fork and its upstream are two remotes on one forge, and both resolve to
                // an account. Asking the wrong one does not fail loudly: it answers about
                // another repository that happens to share the commit.
                if (!string.IsNullOrEmpty(pr.TargetRepository) &&
                    !repo.FullName.Equals(pr.TargetRepository, System.StringComparison.OrdinalIgnoreCase))
                    continue;

                var result = await Models.PullRequestChecksService
                    .GetAsync(account, repo, pr, cancel)
                    .ConfigureAwait(false);

                Models.ForgeLog.Line($"checks {pr.Kind} #{pr.Id} -> {result.Status}");

                if (result.IsOk)
                    return Models.PullRequestChecksService.Merge(pr.Checks, result.Value);

                return pr.Checks;
            }

            return pr.Checks;
        }

        /// <summary>
        ///     The window that lists the local branches with the dead ones already ticked.
        /// </summary>
        public PruneBranches PrepareBranchPruning()
        {
            return new PruneBranches(this);
        }

        /// <summary>
        ///     Which sections of the left panel this repository shows.
        ///
        ///     Two booleans decide whether a list appears: visible, and expanded. The header
        ///     answers to the first; the list under it needs both, which is why each has a
        ///     property of its own rather than sharing one.
        /// </summary>
        public bool IsLocalBranchSectionVisible
        {
            get => UIStates.IsLocalBranchesVisibleInSideBar;
            set => SetSectionVisible(v => UIStates.IsLocalBranchesVisibleInSideBar = v, UIStates.IsLocalBranchesVisibleInSideBar, value);
        }

        public bool IsRemoteSectionVisible
        {
            get => UIStates.IsRemotesVisibleInSideBar;
            set => SetSectionVisible(v => UIStates.IsRemotesVisibleInSideBar = v, UIStates.IsRemotesVisibleInSideBar, value);
        }

        public bool IsTagSectionVisible
        {
            get => UIStates.IsTagsVisibleInSideBar;
            set => SetSectionVisible(v => UIStates.IsTagsVisibleInSideBar = v, UIStates.IsTagsVisibleInSideBar, value);
        }

        public bool IsSubmoduleSectionVisible
        {
            get => UIStates.IsSubmodulesVisibleInSideBar;
            set => SetSectionVisible(v => UIStates.IsSubmodulesVisibleInSideBar = v, UIStates.IsSubmodulesVisibleInSideBar, value);
        }

        public bool IsWorktreeSectionVisible
        {
            get => UIStates.IsWorktreesVisibleInSideBar;
            set => SetSectionVisible(v => UIStates.IsWorktreesVisibleInSideBar = v, UIStates.IsWorktreesVisibleInSideBar, value);
        }

        public bool IsPullRequestSectionVisible
        {
            get => UIStates.IsPullRequestsVisibleInSideBar;
            set => SetSectionVisible(v => UIStates.IsPullRequestsVisibleInSideBar = v, UIStates.IsPullRequestsVisibleInSideBar, value);
        }

        /// <summary>
        ///     A computed property is only as good as what tells it to recompute.
        ///
        ///     The five list properties below read a section's own flag and the folding flag
        ///     upstream owns -- and upstream's setter announces itself and nothing else. So
        ///     folding a section rotated its chevron and left its list on screen: the binding
        ///     was never told to look again. Every fold now re-announces the list that
        ///     depends on it.
        /// </summary>
        protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);

            var dependent = e.PropertyName switch
            {
                nameof(IsLocalBranchGroupExpanded) => nameof(IsLocalBranchListVisible),
                nameof(IsRemoteGroupExpanded) => nameof(IsRemoteListVisible),
                nameof(IsTagGroupExpanded) => nameof(IsTagListVisible),
                nameof(IsSubmoduleGroupExpanded) => nameof(IsSubmoduleListVisible),
                nameof(IsWorktreeGroupExpanded) => nameof(IsWorktreeListVisible),
                _ => null,
            };

            if (dependent != null)
                OnPropertyChanged(dependent);
        }

        // A list needs its section shown and its group expanded. Both, every time.
        public bool IsLocalBranchListVisible => IsLocalBranchSectionVisible && IsLocalBranchGroupExpanded;
        public bool IsRemoteListVisible => IsRemoteSectionVisible && IsRemoteGroupExpanded;
        public bool IsTagListVisible => IsTagSectionVisible && IsTagGroupExpanded;
        public bool IsSubmoduleListVisible => IsSubmoduleSectionVisible && IsSubmoduleGroupExpanded;
        public bool IsWorktreeListVisible => IsWorktreeSectionVisible && IsWorktreeGroupExpanded;

        public SidebarSections HiddenSections { get; } = new();

        /// <summary>
        ///     How many section headers still take their 28 pixels. The panel hands out
        ///     heights by hand and used to count five; counting them for real is the whole
        ///     reason a hidden section gives its room back instead of leaving a gap.
        /// </summary>
        public int VisibleSectionHeaderCount()
        {
            var count = 0;
            if (IsLocalBranchSectionVisible)
                count++;
            if (IsRemoteSectionVisible)
                count++;
            if (IsTagSectionVisible)
                count++;
            if (IsSubmoduleSectionVisible)
                count++;
            if (IsWorktreeSectionVisible)
                count++;

            // Upstream's pinned branches since 2026.25: a header only when something is
            // pinned, and not one of the sections this fork lets you hide.
            if (HasPinnedBranches)
                count++;
            return count;
        }

        private void SetSectionVisible(Action<bool> assign, bool current, bool value)
        {
            if (current == value)
                return;

            assign(value);
            OnPropertyChanged(nameof(IsLocalBranchSectionVisible));
            OnPropertyChanged(nameof(IsRemoteSectionVisible));
            OnPropertyChanged(nameof(IsTagSectionVisible));
            OnPropertyChanged(nameof(IsSubmoduleSectionVisible));
            OnPropertyChanged(nameof(IsWorktreeSectionVisible));
            OnPropertyChanged(nameof(IsPullRequestSectionVisible));
            OnPropertyChanged(nameof(IsLocalBranchListVisible));
            OnPropertyChanged(nameof(IsRemoteListVisible));
            OnPropertyChanged(nameof(IsTagListVisible));
            OnPropertyChanged(nameof(IsSubmoduleListVisible));
            OnPropertyChanged(nameof(IsWorktreeListVisible));

            RefreshHiddenSections();
        }

        /// <summary>
        ///     Rebuilds the row of chips that brings a hidden section back.
        /// </summary>
        public void RefreshHiddenSections()
        {
            var hidden = new List<SidebarSection>();

            void Consider(bool visible, string key, string label, Action restore)
            {
                if (!visible)
                    hidden.Add(new SidebarSection { Key = key, Label = label, Restore = restore });
            }

            Consider(IsLocalBranchSectionVisible, "local", App.Text("Repository.LocalBranches"), () => IsLocalBranchSectionVisible = true);
            Consider(IsRemoteSectionVisible, "remote", App.Text("Repository.Remotes"), () => IsRemoteSectionVisible = true);
            Consider(IsTagSectionVisible, "tag", App.Text("Repository.Tags"), () => IsTagSectionVisible = true);
            Consider(IsSubmoduleSectionVisible, "submodule", App.Text("Repository.Submodules"), () => IsSubmoduleSectionVisible = true);
            Consider(IsWorktreeSectionVisible, "worktree", App.Text("Repository.Worktrees"), () => IsWorktreeSectionVisible = true);
            Consider(IsPullRequestSectionVisible, "pr", App.Text("Repository.PullRequests"), () => IsPullRequestSectionVisible = true);

            HiddenSections.Rebuild(hidden);
        }

        public bool HasForge() => ResolveForges().Count > 0;

        /// <summary>
        ///     Which forge each remote lives on, by remote name.
        ///
        ///     A declared account wins over the address, because a self-hosted GitLab answers
        ///     to a name nothing can recognise — being told is the only way to know.
        /// </summary>
        public Dictionary<string, Models.ForgeKind> GetRemoteKinds()
        {
            var map = new Dictionary<string, Models.ForgeKind>(StringComparer.OrdinalIgnoreCase);

            foreach (var remote in Remotes)
            {
                if (!Models.Forge.TryParse(remote, out var parsed))
                    continue;

                var account = Preferences.Instance.FindForgeAccount(parsed);
                map[remote.Name] = account?.Kind ?? parsed.Kind;
            }

            return map;
        }

        /// <summary>
        ///     Forget what this repository's forges told us, so the next question reaches
        ///     them. What a fetch or a manual refresh should do.
        /// </summary>
        public void InvalidatePullRequests()
        {
            foreach (var (account, repo) in ResolveForges())
                Models.PullRequestService.Invalidate(account, repo);
        }

        /// <summary>
        ///     Every remote that a configured account covers and a connector can answer for.
        ///     An empty list is the ordinary case and never an error.
        /// </summary>
        private List<(Models.ForgeAccount, Models.ForgeRepository)> ResolveForges()
        {
            var found = new List<(Models.ForgeAccount, Models.ForgeRepository)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var remote in Remotes)
            {
                if (!Models.Forge.TryParse(remote, out var parsed))
                    continue;

                if (!seen.Add(parsed.FullName))
                    continue;

                var account = Preferences.Instance.FindForgeAccount(parsed);
                if (account != null && Models.PullRequestService.Supports(account.Kind))
                    found.Add((account, parsed));
            }

            return found;
        }

        /// <summary>
        ///     Show this branch in the graph, and nothing else.
        ///
        ///     Upstream already knows how: <c>SetBranchFilterMode</c> takes a
        ///     <c>clearExists</c> flag that empties the filter list before adding the new
        ///     one, and it pulls in the tracked remote branch on its own -- which is what
        ///     anyone soloing a local branch means. Nothing had ever called it with
        ///     <c>true</c>: the gesture was the missing half, not the mechanism.
        /// </summary>
        public void ShowOnlyInHistory(Models.Branch branch)
        {
            var node = FindBranchNode(branch.IsLocal ? _localBranchTrees : _remoteBranchTrees, branch.FullName);
            if (node != null)
                ShowOnlyInHistory(node);
        }

        /// <summary>
        ///     This fork's rules go as well -- a pattern left behind would hide or add branches
        ///     to what was asked to be shown alone -- and whatever went is offered back.
        /// </summary>
        public void ShowOnlyInHistory(BranchTreeNode node)
        {
            var before = SnapshotHistoryFilters();
            var upstream = node.Backend is Models.Branch { Upstream: { Length: > 0 } u } ? u : string.Empty;

            _historyReportSuppressed++;
            _uiStates.HistoryRules.Clear();
            SetBranchFilterMode(node, Models.FilterMode.Included, true, true);
            _historyReportSuppressed--;

            ReportDroppedHistoryFilters(before, node.Path, upstream);
        }

        /// <summary>
        ///     The same for a tag. <c>SetTagFilterMode</c> has no such flag, so the list is
        ///     emptied here; the refresh it triggers rebuilds every mark in the trees from
        ///     what is left, so nothing stays lit behind.
        /// </summary>
        public void ShowOnlyInHistory(Models.Tag tag)
        {
            var before = SnapshotHistoryFilters();

            _historyReportSuppressed++;
            _uiStates.HistoryFilters.Clear();
            _uiStates.HistoryRules.Clear();
            SetTagFilterMode(tag, Models.FilterMode.Included);
            _historyReportSuppressed--;

            ReportDroppedHistoryFilters(before, tag.Name);
        }

        /// <summary>
        ///     Whether anything is filtered at all, so that the way back is offered only
        ///     where it would do something.
        ///
        ///     It matters more than it sounds: until now the only way to clear a filter was
        ///     a button in a bar that itself only appears once a filter exists. Someone who
        ///     hid a branch and forgot had to find that bar.
        /// </summary>
        public bool HasHistoryFilters
        {
            get => _uiStates is not null && (_uiStates.HistoryFilters.Count > 0 || _uiStates.HistoryRules.Count > 0);
        }

        /// <summary>
        ///     Whether stashes are drawn in the graph.
        /// </summary>
        public bool ShowStashesInGraph
        {
            get => _uiStates is { ShowStashesInGraph: true };
        }

        public void ToggleStashesInGraph()
        {
            if (_uiStates == null)
                return;

            _uiStates.ShowStashesInGraph = !_uiStates.ShowStashesInGraph;
            RefreshCommits();
        }

        /// <summary>
        ///     The stashes the graph should carry, or an empty list.
        ///
        ///     Asked for again rather than read from the stashes page, which is refreshed by
        ///     a task of its own and would be one beat behind. `git stash list` costs
        ///     nothing.
        /// </summary>
        public async Task<List<Models.Stash>> LoadGraphStashesAsync()
        {
            if (!ShowStashesInGraph)
                return [];

            return await new Commands.QueryStashes(FullPath)
                .GetResultAsync()
                .ConfigureAwait(false);
        }

        /// <summary>
        ///     The stash commits, added to the revision list by hand.
        ///
        ///     `--all` would not do: it reaches refs/stash, which is only the newest one.
        ///     Every older stash is an entry in that ref's reflog and is reachable from
        ///     nothing at all, so each has to be named.
        /// </summary>
        public static string GraphStashRevisions(List<Models.Stash> stashes)
        {
            if (stashes.Count == 0)
                return string.Empty;

            var builder = new StringBuilder();
            foreach (var stash in stashes)
                builder.Append(' ').Append(stash.SHA);

            return builder.ToString();
        }

        /// <summary>
        ///     Turn the stash commits into single nodes, and drop what came in with them.
        ///
        ///     A stash is three commits, not one: the work, the index, and the untracked
        ///     files. Naming it in the revision list drags all three in, so the two extra
        ///     ones are removed here and the stash keeps only its first parent -- the commit
        ///     it was taken from. What is left hangs off the history where the work was
        ///     interrupted, which is the whole point of showing it.
        ///
        ///     The two extras are reachable from nothing else, so removing them takes away
        ///     exactly what naming the stash brought.
        /// </summary>
        public static void AttachGraphStashes(List<Models.Commit> commits, List<Models.Stash> stashes)
        {
            if (stashes.Count == 0)
                return;

            var names = new Dictionary<string, string>();
            var internals = new HashSet<string>();

            foreach (var stash in stashes)
            {
                names[stash.SHA] = stash.Name;
                for (var i = 1; i < stash.Parents.Count; i++)
                    internals.Add(stash.Parents[i]);
            }

            for (var i = commits.Count - 1; i >= 0; i--)
            {
                var commit = commits[i];

                if (internals.Contains(commit.SHA) && !names.ContainsKey(commit.SHA))
                {
                    commits.RemoveAt(i);
                    continue;
                }

                if (!names.TryGetValue(commit.SHA, out var name))
                    continue;

                commit.StashName = name;
                if (commit.Parents.Count > 1)
                    commit.Parents.RemoveRange(1, commit.Parents.Count - 1);
            }
        }

        /// <summary>
        ///     The working copy of this repository's main worktree: its own path unless it is a
        ///     linked worktree. What a worktree tab is grouped under.
        ///
        ///     Read off the git directory the way the constructor reads it, through the one
        ///     helper both share; a repository that cannot be placed stands for itself.
        /// </summary>
        public string MainWorktreePath => Models.WorktreeLayout.MainPathOf(GitDir) ?? FullPath;

        /// <summary>
        ///     Whether the commit a stash was taken from can be reached in the graph.
        ///
        ///     Asked before offering the jump, because the honest answer is often no and the
        ///     failure is silent otherwise: NavigateTo falls back to querying the single commit
        ///     and opens the detail panel without scrolling anywhere, so the user clicks and
        ///     nothing appears to happen. A parent can be missing for ordinary reasons -- the
        ///     history window is capped, a branch filter is on, or the stash was taken on a
        ///     branch that has since been deleted, leaving the parent referenced by nothing.
        /// </summary>
        public bool CanNavigateToStashOrigin(Models.Stash stash)
        {
            if (stash == null || stash.Parents.Count == 0)
                return false;

            var commits = _histories?.Commits;
            if (commits == null)
                return false;

            foreach (var c in commits)
            {
                if (c.SHA.Equals(stash.Parents[0], StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        /// <summary>
        ///     Goes to the commit the stash was taken from.
        ///
        ///     That commit, not the stash itself, is what answers "where on the branch was this
        ///     made". It is also the only target that exists whatever the settings: a stash gets
        ///     a row of its own only when ShowStashesInGraph is on, and flipping that option
        ///     here would reshape the graph and force a full reload for the sake of one click.
        ///     AttachGraphStashes keeps the first parent for exactly this reason.
        /// </summary>
        public void NavigateToStashOrigin(Models.Stash stash)
        {
            if (stash == null || stash.Parents.Count == 0)
                return;

            if (!CanNavigateToStashOrigin(stash))
            {
                SendNotification(App.Text("StashCM.GotoOrigin.Missing"), true);
                return;
            }

            NavigateToCommit(stash.Parents[0]);
        }

        /// <summary>
        ///     The stash has a row of its own only when it is drawn in the graph.
        /// </summary>
        public bool CanNavigateToStashRow(Models.Stash stash)
        {
            return stash != null && ShowStashesInGraph;
        }

        public void NavigateToStashRow(Models.Stash stash)
        {
            if (CanNavigateToStashRow(stash))
                NavigateToCommit(stash.SHA);
        }

        /// <summary>
        ///     Shows the stash on the page that owns it.
        ///
        ///     A search filter can hide the row it selects, and clearing somebody's filter to
        ///     make room would be presumptuous; the selection is set either way, so the detail
        ///     pane still fills.
        /// </summary>
        public void RevealStashInPage(Models.Stash stash)
        {
            if (stash == null || _stashesPage == null)
                return;

            SelectedViewIndex = 2;
            _stashesPage.SelectedStash = stash;
        }

        /// <summary>
        ///     Whether the work in progress gets a row at the head of the graph.
        /// </summary>
        public bool ShowUncommittedInGraph
        {
            get => _uiStates is { ShowUncommittedInGraph: true };
        }

        public void ToggleUncommittedInGraph()
        {
            if (_uiStates == null)
                return;

            _uiStates.ShowUncommittedInGraph = !_uiStates.ShowUncommittedInGraph;
            _hadUncommittedRow = _uiStates.ShowUncommittedInGraph && LocalChangesCount > 0;
            RefreshCommits();
        }

        /// <summary>
        ///     Put the work in progress at the head of the graph, hanging off HEAD.
        ///
        ///     Three conditions, and each has a reason. Something to show, or the row would
        ///     claim work that does not exist. A HEAD in the loaded window, or there is
        ///     nothing to hang it from -- which is exactly what a filter that leaves the
        ///     current branch out produces, and the row has to go with it. And the row goes
        ///     first, because the list runs newest first and uncommitted work is newer than
        ///     anything in it.
        /// </summary>
        public void AttachUncommittedRow(List<Models.Commit> commits)
        {
            if (!ShowUncommittedInGraph || IsBare || LocalChangesCount == 0)
                return;

            var head = commits.Find(x => x.IsCurrentHead);
            if (head == null)
                return;

            var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var row = new Models.Commit()
            {
                SHA = Models.Commit.UNCOMMITTED_SHA,
                Subject = App.Text("Graph.Uncommitted"),
                Author = Models.User.Invalid,
                Committer = Models.User.Invalid,
                AuthorTime = now,
                CommitterTime = now,

                // Drawn like the history it sits on rather than greyed out as an unmerged
                // side branch: it is the tip of the branch that is checked out.
                IsMerged = true,
            };

            row.Parents.Add(head.SHA);
            commits.Insert(0, row);
        }

        /// <summary>
        ///     Reload the history when the work in progress appears or disappears.
        ///
        ///     Only on that crossing: what changed inside the working copy is the working
        ///     copy's business, and the row says nothing about it.
        /// </summary>
        public void SyncUncommittedRow(int count)
        {
            // Le panneau montre la copie de travail : il doit dire ce qu'elle dit.
            if (_histories?.DetailContext is UncommittedDetail shown)
                shown.Reload();

            var wanted = ShowUncommittedInGraph && count > 0;
            if (wanted == _hadUncommittedRow)
                return;

            _hadUncommittedRow = wanted;
            RefreshCommits();
        }

        /// <summary>
        ///     The order in which branches hold the leftmost columns of the graph: this
        ///     repository's own, or else the default of the preferences.
        /// </summary>
        public List<string> LaneOrder
        {
            get => _uiStates is { LaneOrder.Count: > 0 } ? _uiStates.LaneOrder : Preferences.Instance.DefaultLaneOrder;
        }

        /// <summary>
        ///     Whether this repository has an order of its own rather than the default one.
        /// </summary>
        public bool HasOwnLaneOrder
        {
            get => _uiStates is { LaneOrder.Count: > 0 };
        }

        public int LaneOrderIndexOf(Models.Branch branch)
        {
            return Models.LaneOrder.IndexOf(LaneOrder, branch);
        }

        /// <summary>
        ///     Sets this repository's own order; an empty one goes back to the default.
        ///
        ///     Reloads rather than merely redrawing: the lane a commit sits in decides its
        ///     left margin, and a margin is not observable -- changing one behind the grid's
        ///     back leaves every row measured for the old layout.
        /// </summary>
        public void SetLaneOrder(List<string> entries)
        {
            if (_uiStates == null)
                return;

            _uiStates.LaneOrder = entries ?? [];
            _uiStates.Save();
            RefreshCommits();
        }

        /// <summary>
        ///     Moves a branch within the order, adding it when it is not there: to the front
        ///     for a position of 0, to the end for -1. The default order is copied into this
        ///     repository first, so changing it here leaves every other repository alone.
        /// </summary>
        public void PlaceInLaneOrder(Models.Branch branch, int position)
        {
            var entries = new List<string>(LaneOrder);
            var index = Models.LaneOrder.IndexOf(entries, branch);
            var entry = index >= 0 ? entries[index] : Models.LaneOrder.EntryFor(branch);
            if (index >= 0)
                entries.RemoveAt(index);

            if (position < 0 || position > entries.Count)
                entries.Add(entry);
            else
                entries.Insert(position, entry);

            SetLaneOrder(entries);
        }

        /// <summary>
        ///     Takes out of the order the entry that names this branch.
        /// </summary>
        public void RemoveFromLaneOrder(Models.Branch branch)
        {
            var entries = new List<string>(LaneOrder);
            var index = Models.LaneOrder.IndexOf(entries, branch);
            if (index < 0)
                return;

            entries.RemoveAt(index);

            // Emptied, the repository's own order would fall back to the default -- which
            // may hold the very branch just taken out. Keep an order of its own instead.
            if (entries.Count == 0 && Preferences.Instance.DefaultLaneOrder.Count > 0)
                entries.Add("-");

            SetLaneOrder(entries);
        }

        /// <summary>
        ///     The git directory shared by every worktree of this clone -- the repository's own
        ///     GitDir, except in a linked worktree, where GitDir is the worktree's private one.
        /// </summary>
        public string GitCommonDir => _gitCommonDir;

        /// <summary>
        ///     Hides a planned set of changes from the local changes, for this clone alone:
        ///     patterns into info/exclude, the skip-worktree bit on tracked files.
        ///
        ///     The tracked part is refused in a sparse checkout. Git marks every file outside
        ///     the sparse cone with that same bit, and a list of "files excluded by hand" would
        ///     then be mixed with those -- clearing the wrong one would check out a file the
        ///     sparse checkout was keeping away.
        /// </summary>
        public async Task ExcludeLocallyAsync(Models.LocalExcludePlan plan)
        {
            if (plan == null || plan.IsEmpty || plan.Refusal != null)
                return;

            using var lockWatcher = LockWatcher();
            var log = CreateLog("Exclude Locally");

            if (plan.SkipWorktree.Count > 0)
            {
                var sparse = await new Commands.Config(FullPath).GetAsync("core.sparseCheckout");
                if (Models.LocalExclude.IsGitTrue(sparse))
                {
                    log.Complete();
                    SendNotification(App.Text("LocalExclude.SparseCheckout"), true);
                    return;
                }

                if (!await Commands.SkipWorktree.RunAsync(FullPath, plan.SkipWorktree, true, log))
                {
                    log.Complete();
                    MarkWorkingCopyDirtyManually();
                    return;
                }
            }

            if (plan.Patterns.Count > 0)
            {
                var file = Models.LocalExclude.FileOf(_gitCommonDir);
                try
                {
                    var added = await Models.LocalExclude.AppendAsync(file, plan.Patterns);
                    log.AppendLine($"$ append to {file}");
                    foreach (var p in added)
                        log.AppendLine(p);
                }
                catch (Exception e)
                {
                    log.AppendLine(e.Message);
                    SendNotification($"Failed to write {file}: {e.Message}", true);
                }
            }

            log.Complete();
            MarkWorkingCopyDirtyManually();
        }

        /// <summary>
        ///     The index of the "Excluded Locally" page among the repository's pages: after
        ///     upstream's three, dashboard, local changes and stashes.
        /// </summary>
        public const int LOCAL_EXCLUSIONS_VIEW_INDEX = 3;

        public LocalExclusionsPage LocalExclusionsPage => _localExclusionsPage ??= new LocalExclusionsPage(this);

        /// <summary>
        ///     How many patterns and frozen files the page lists. Its entry in the page bar is
        ///     shown only when this is not zero, unless the preference keeps it there.
        /// </summary>
        public int LocalExclusionsCount
        {
            get => _localExclusionsCount;
            private set => SetProperty(ref _localExclusionsCount, value);
        }

        public bool IsLocalExclusionsVisible => SelectedViewIndex == LOCAL_EXCLUSIONS_VIEW_INDEX;

        /// <summary>
        ///     Called after every refresh of the local changes. Reads the exclusions again only
        ///     when the index or info/exclude has changed since the last time -- the two places
        ///     they live -- so the common case, a file saved, costs two file stats.
        /// </summary>
        public void RefreshLocalExclusionsIfChanged()
        {
            if (IsBare)
                return;

            var stamp = $"{StampOf(Path.Combine(GitDir, "index"))}|{StampOf(Models.LocalExclude.FileOf(_gitCommonDir))}";
            if (stamp.Equals(_localExclusionsStamp, StringComparison.Ordinal))
                return;

            _localExclusionsStamp = stamp;
            _ = LocalExclusionsPage.ReloadAsync(IsLocalExclusionsVisible);
        }

        /// <summary>
        ///     Takes the new count, and leaves the page if it is on screen with nothing left to
        ///     show and its entry is about to disappear from under it.
        /// </summary>
        internal void OnLocalExclusionsReloaded(int count)
        {
            LocalExclusionsCount = count;

            if (count == 0 && IsLocalExclusionsVisible && !Preferences.Instance.ShowLocalExclusionsPage)
                SelectedViewIndex = 1;
        }

        private static string StampOf(string file)
        {
            try
            {
                var info = new FileInfo(file);
                return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.Length}" : "-";
            }
            catch
            {
                return "?";
            }
        }

        private LocalExclusionsPage _localExclusionsPage = null;
        private int _localExclusionsCount = 0;
        private string _localExclusionsStamp = null;

        private bool _hadUncommittedRow = false;

        private static readonly Dictionary<string, Models.PullRequest> EMPTY = [];
    }
}
