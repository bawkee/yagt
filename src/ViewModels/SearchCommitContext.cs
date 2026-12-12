using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class SearchCommitContext : ObservableObject
    {
        public int Method
        {
            get => _method;
            set
            {
                if (SetProperty(ref _method, value))
                {
                    UpdateSuggestions();
                    _ = StartSearchAsync();
                }
            }
        }

        public string Filter
        {
            get => _filter;
            set
            {
                if (SetProperty(ref _filter, value))
                {
                    _cancellation?.Cancel();
                    IsQuerying = false;
                    UpdateSuggestions();
                }
            }
        }

        public bool OnlySearchCurrentBranch
        {
            get => _onlySearchCurrentBranch;
            set
            {
                if (SetProperty(ref _onlySearchCurrentBranch, value))
                    _ = StartSearchAsync();
            }
        }

        public bool IsFocusedHistory
        {
            get => _histories.IsHistoryFocused;
        }

        public List<object> Suggestions
        {
            get => _suggestions;
            private set => SetProperty(ref _suggestions, value);
        }

        public bool IsQuerying
        {
            get => _isQuerying;
            private set => SetProperty(ref _isQuerying, value);
        }

        public List<Models.Commit> Results
        {
            get => _results;
            private set
            {
                if (SetProperty(ref _results, value))
                    OnPropertyChanged(nameof(HasNoResults));
            }
        }

        public bool HasNoResults
        {
            get => _results is { Count: 0 };
        }

        public Models.Commit Selected
        {
            get => _selected;
            set
            {
                if (SetProperty(ref _selected, value) && value != null)
                    _histories.NavigateTo(value.SHA);
            }
        }

        public SearchCommitContext(string repo, Histories histories)
        {
            _repo = repo;
            _histories = histories;
        }

        public void ClearFilter()
        {
            Filter = string.Empty;
            Selected = null;
            Results = null;
            _searchedScope = null;
        }

        public void NotifyFocusChanged()
        {
            OnPropertyChanged(nameof(IsFocusedHistory));
        }

        // Called after the history list was replaced. Focused searches only list commits present in the
        // loaded history, so results must be rebuilt when the focus scope changed or was still loading.
        public void OnHistoryChanged()
        {
            if (_searchedScope == null || string.IsNullOrEmpty(_filter))
                return;

            if (_searchedScope.Equals(GetScopeKey(), StringComparison.Ordinal) && !_searchedWhileLoading)
                return;

            _ = StartSearchAsync();
        }

        public Task<bool> StartSearchAsync()
        {
            _cancellation?.Cancel();
            IsQuerying = false;
            Results = null;
            Selected = null;
            Suggestions = null;
            _searchedScope = null;

            if (string.IsNullOrEmpty(_filter))
                return Task.FromResult(false);

            IsQuerying = true;
            _cancellation = new();
            var token = _cancellation.Token;
            var filter = _filter;
            var method = (Models.CommitSearchMethod)_method;
            var onlyCurrentBranch = _onlySearchCurrentBranch;

            // In focused history only the commits of the focused refs are reachable from the history list.
            var focused = _histories.IsHistoryFocused;
            var focusedRefs = focused ? _histories.GetHistoryRefs() : null;
            var firstParentOnly = _histories.HasShowFlag(Models.HistoryShowFlags.FirstParentOnly);
            var loaded = focused ? _histories.Commits : null;
            _searchedScope = GetScopeKey();
            _searchedWhileLoading = focused && _histories.IsLoading;

            return Task.Run(async () =>
            {
                var result = new List<Models.Commit>();

                if (focused && focusedRefs.Count == 0)
                {
                    // Nothing is focused yet, so there is nothing to navigate to.
                }
                else if (method == Models.CommitSearchMethod.BySHA)
                {
                    var isCommitSHA = await new Commands.IsCommitSHA(_repo, filter)
                        .GetResultAsync()
                        .ConfigureAwait(false);

                    if (isCommitSHA)
                    {
                        var commit = await new Commands.QuerySingleCommit(_repo, filter)
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        if (commit != null)
                        {
                            if (!focused)
                            {
                                commit.IsMerged = await new Commands.IsAncestor(_repo, commit.SHA, "HEAD")
                                    .GetResultAsync()
                                    .ConfigureAwait(false);
                            }

                            result.Add(commit);
                        }
                    }
                }
                else if (focused)
                {
                    result = await new Commands.QueryCommits(_repo, filter, method, false, focusedRefs, firstParentOnly)
                        .GetResultAsync()
                        .ConfigureAwait(false);
                }
                else if (onlyCurrentBranch)
                {
                    result = await new Commands.QueryCommits(_repo, filter, method, true)
                        .GetResultAsync()
                        .ConfigureAwait(false);

                    foreach (var c in result)
                        c.IsMerged = true;
                }
                else
                {
                    result = await new Commands.QueryCommits(_repo, filter, method, false)
                        .GetResultAsync()
                        .ConfigureAwait(false);

                    if (result.Count > 0)
                    {
                        var set = await new Commands.QueryCurrentBranchCommitHashes(_repo, result[^1].CommitterTime)
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        foreach (var c in result)
                            c.IsMerged = set.Contains(c.SHA);
                    }
                }

                if (focused)
                {
                    // Keep only commits the focused history list contains, so every result can be navigated to.
                    var loadedBySHA = new Dictionary<string, Models.Commit>(StringComparer.Ordinal);
                    foreach (var c in loaded)
                        loadedBySHA[c.SHA] = c;

                    var navigable = new List<Models.Commit>();
                    foreach (var c in result)
                    {
                        if (loadedBySHA.TryGetValue(c.SHA, out var inHistory))
                        {
                            c.IsMerged = inHistory.IsMerged;
                            navigable.Add(c);
                        }
                    }

                    result = navigable;
                }

                return await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !_histories.IsSearchingCommits)
                        return false;

                    IsQuerying = false;
                    Results = result;
                    if (method == Models.CommitSearchMethod.BySHA && result.Count == 1)
                        Selected = result[0];

                    return true;
                });
            });
        }

        public void EndSearch()
        {
            if (_cancellation is { IsCancellationRequested: false })
                _cancellation.Cancel();

            _worktreeFiles = null;
            _authors = null;
            _searchedScope = null;

            IsQuerying = false;
            Suggestions = null;
            Results = null;
            GC.Collect();
        }

        private string GetScopeKey()
        {
            if (!_histories.IsHistoryFocused)
                return string.Empty;

            var firstParent = _histories.HasShowFlag(Models.HistoryShowFlags.FirstParentOnly) ? '1' : '0';
            var simplified = _histories.HasShowFlag(Models.HistoryShowFlags.SimplifyByDecoration) ? '1' : '0';
            return $"{firstParent}{simplified}\0{string.Join('\0', _histories.GetHistoryRefs())}";
        }

        private void UpdateSuggestions()
        {
            if (_method == (int)Models.CommitSearchMethod.ByAuthor)
            {
                if (_authors == null)
                {
                    if (_requestingAuthors)
                        return;

                    _requestingAuthors = true;

                    Task.Run(async () =>
                    {
                        var authors = await new Commands.QueryAuthors(_repo)
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        Dispatcher.UIThread.Post(() =>
                        {
                            _requestingAuthors = false;

                            if (_histories.IsSearchingCommits)
                            {
                                _authors = authors;
                                UpdateSuggestions();
                            }
                        });
                    });

                    return;
                }

                if (_authors.Count == 0 || _filter.Length < 2)
                {
                    Suggestions = null;
                    return;
                }

                var matched = new List<object>();
                foreach (var author in _authors)
                {
                    if (author.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase) ||
                        author.Email.Contains(_filter, StringComparison.OrdinalIgnoreCase))
                        matched.Add(author);
                }

                Suggestions = matched;
            }
            else if (_method == (int)Models.CommitSearchMethod.ByPath)
            {
                if (_worktreeFiles == null)
                {
                    if (_requestingWorktreeFiles)
                        return;

                    _requestingWorktreeFiles = true;

                    Task.Run(async () =>
                    {
                        var files = await new Commands.QueryRevisionFileNames(_repo, "HEAD")
                            .GetResultAsync()
                            .ConfigureAwait(false);

                        Dispatcher.UIThread.Post(() =>
                        {
                            _requestingWorktreeFiles = false;

                            if (_histories.IsSearchingCommits)
                            {
                                _worktreeFiles = files;
                                UpdateSuggestions();
                            }
                        });
                    });

                    return;
                }

                if (_worktreeFiles.Count == 0 || _filter.Length < 3)
                {
                    Suggestions = null;
                    return;
                }

                var matched = new List<object>();
                foreach (var file in _worktreeFiles)
                {
                    if (file.Contains(_filter, StringComparison.OrdinalIgnoreCase) && file.Length != _filter.Length)
                        matched.Add(file);
                }

                Suggestions = matched;
            }
            else
            {
                Suggestions = null;
                return;
            }
        }

        private string _repo = null;
        private Histories _histories = null;
        private CancellationTokenSource _cancellation = null;
        private int _method = (int)Models.CommitSearchMethod.ByMessage;
        private string _filter = string.Empty;
        private bool _onlySearchCurrentBranch = false;
        private string _searchedScope = null;
        private bool _searchedWhileLoading = false;
        private bool _isQuerying = false;
        private List<Models.Commit> _results = null;
        private Models.Commit _selected = null;
        private bool _requestingWorktreeFiles = false;
        private List<string> _worktreeFiles = null;
        private bool _requestingAuthors = false;
        private List<Models.User> _authors = null;
        private List<object> _suggestions = null;
    }
}
