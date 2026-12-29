# Service verification

Run `dotnet test tests/Forehold.Service.Tests` on Linux with .NET 11. Program.Build accepts a trusted engine handler factory and clock for fixtures. Tests use local Kestrel and in-process cluster sessions without contacting a cluster. The lifecycle fixture serves a disposable Unix socket. To include workload preview and confirmation tests, set ENVTEST_ASSETS as in [envtest](envtest.md) and run only inside the disposable harness after building the test project.

```sh
dotnet build tests/Forehold.Service.Tests -c Release
python3 tools/envtest/run.py env FOREHOLD_TEST_WORKLOAD=isolated-envtest dotnet test tests/Forehold.Service.Tests -c Release --no-build
```

Live backends, TLS provisioning and native publishing require deployment verification.
