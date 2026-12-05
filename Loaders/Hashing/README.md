The updater uses the seed-zero XXH3-128 implementation from dotnet/runtime v10.0.15. The streaming API and SIMD code are compiled as part of LlamaLibrary's runtime source tree so RebornBuddy can resolve the implementation directly.

The sources have an internal namespace, explicit usings and a file-local NET symbol for source compilation. The two resource strings are inlined and the short-input XXH64 avalanche routine comes from the same upstream revision. The adjacent notices cover the .NET and xxHash sources.
