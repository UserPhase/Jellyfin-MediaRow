using Xunit;

// Several test fixtures mutate the static MediarowPlugin.Instance singleton; serialize test collections so they never race in CI.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
