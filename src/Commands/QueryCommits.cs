using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;

namespace SourceGit.Commands
{
    public class QueryCommits : Command
    {
        public QueryCommits(string repo, string limits, bool markMerged = true)
        {
            WorkingDirectory = repo;
            Context = repo;
            Args = $"log --no-show-signature --decorate=full --format=%H%x00%P%x00%D%x00%aN±%aE%x00%at%x00%cN±%cE%x00%ct%x00%s {limits}";
            _markMerged = markMerged;
        }

        public QueryCommits(string repo, string filter, Models.CommitSearchMethod method, bool onlyCurrentBranch,
            IReadOnlyList<string> focusedRefs = null, bool firstParentOnly = false)
        {
            var builder = new StringBuilder();
            builder.Append("log -1000 --date-order --no-show-signature --decorate=full --format=%H%x00%P%x00%D%x00%aN±%aE%x00%at%x00%cN±%cE%x00%ct%x00%s ");

            if (focusedRefs != null)
            {
                // Search only what the focused history shows, following the same refs and parent traversal.
                if (firstParentOnly)
                    builder.Append("--first-parent ");

                foreach (var reference in focusedRefs)
                    builder.Append(reference.Quoted()).Append(' ');
            }
            else if (!onlyCurrentBranch)
            {
                builder.Append("--branches --remotes ");
            }

            if (method == Models.CommitSearchMethod.ByAuthor)
            {
                builder.Append("-i --author=").Append(filter.Quoted());
            }
            else if (method == Models.CommitSearchMethod.ByMessage)
            {
                var words = filter.Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
                foreach (var word in words)
                    builder.Append("--grep=").Append(word.Trim().Quoted()).Append(' ');
                builder.Append("--all-match -i");
            }
            else if (method == Models.CommitSearchMethod.ByPath)
            {
                builder.Append("-- ").Append(filter.Quoted());
            }
            else
            {
                builder.Append("-G").Append(filter.Quoted());
            }

            WorkingDirectory = repo;
            Context = repo;
            Args = builder.ToString();
            _markMerged = false;
        }

        public async Task<List<Models.Commit>> GetResultAsync()
        {
            var commits = new List<Models.Commit>();
            try
            {
                using var proc = new Process();
                proc.StartInfo = CreateGitStartInfo(true);
                proc.Start();

                using var cancellation = CancellationToken.Register(() =>
                {
                    try
                    {
                        if (!proc.HasExited)
                            proc.Kill(true);
                    }
                    catch (InvalidOperationException)
                    {
                        // The query may finish while cancellation is being requested.
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                        // A process that is already exiting may no longer be accessible.
                    }
                });
                var stderr = proc.StandardError.ReadToEndAsync();

                var findHead = false;
                while (await proc.StandardOutput.ReadLineAsync(CancellationToken).ConfigureAwait(false) is { } line)
                {
                    var parts = line.Split('\0');
                    if (parts.Length != 8)
                        continue;

                    var commit = new Models.Commit() { SHA = parts[0] };
                    commit.ParseParents(parts[1]);
                    commit.ParseDecorators(parts[2]);
                    commit.Author = Models.User.FindOrAdd(parts[3]);
                    commit.AuthorTime = ulong.Parse(parts[4]);
                    commit.Committer = Models.User.FindOrAdd(parts[5]);
                    commit.CommitterTime = ulong.Parse(parts[6]);
                    commit.Subject = parts[7];
                    commits.Add(commit);

                    if (!findHead && commit.IsMerged)
                        findHead = true;
                }

                await proc.WaitForExitAsync(CancellationToken).ConfigureAwait(false);
                var error = await stderr.ConfigureAwait(false);
                if (proc.ExitCode != 0)
                {
                    if (RaiseError && !string.IsNullOrWhiteSpace(error))
                        RaiseException(error.Trim());
                    return [];
                }

                if (_markMerged && !findHead && commits.Count > 0)
                {
                    // Other refs can have history even when the current branch is unborn.
                    var head = await new QueryRevisionByRefName(WorkingDirectory, "HEAD") { CancellationToken = CancellationToken }
                        .GetResultAsync()
                        .ConfigureAwait(false);
                    if (string.IsNullOrEmpty(head))
                        return commits;

                    var set = await new QueryHistoryCommitHashes(WorkingDirectory, [head], commits, false) { CancellationToken = CancellationToken }
                        .GetResultAsync()
                        .ConfigureAwait(false);

                    foreach (var c in commits)
                    {
                        if (set.Contains(c.SHA))
                            c.IsMerged = true;
                    }
                }
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                if (RaiseError && !CancellationToken.IsCancellationRequested)
                    RaiseException($"Failed to query commits. Reason: {e.Message}");
            }

            return commits;
        }

        private bool _markMerged = false;
    }
}
