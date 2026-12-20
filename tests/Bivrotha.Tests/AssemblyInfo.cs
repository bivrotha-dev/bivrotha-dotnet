using Xunit;

// EnvTests.ApiKeyPrefixWarnsOnce swaps the process-wide Console.Error; test classes that build clients with a
// non-bvk_ key at the same time would write their warning into it.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
