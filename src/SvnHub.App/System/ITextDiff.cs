namespace SvnHub.App.System;

public interface ITextDiff
{
    string Unified(string before, string after, CancellationToken cancellationToken);
}
