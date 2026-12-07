using Kittex.Core;

if (args.Length >= 2 && string.Equals(args[0], "--ensure-corpus", StringComparison.OrdinalIgnoreCase))
{
    SampleArtifactCorpus.EnsureCorpusFiles(args[1], overwrite: true);
    return 0;
}

return await DocumentWorkerHost.RunAsync(args).ConfigureAwait(false);
