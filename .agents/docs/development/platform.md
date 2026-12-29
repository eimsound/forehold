# Kubeconfig files and host credentials

The [in-process client](clusters.md) reads files on the execution host, either Desktop or Service. [KubeConfig.Load](../../../src/Forehold.Clusters/KubeConfig.cs) uses the request's file list, falling back to `KUBECONFIG` and then `~/.kube/config`. It splits paths on `Path.PathSeparator`, resolves absolute paths and reads up to 1 MiB in total with `File.OpenRead`. Normal filesystem symlink resolution applies. In a merged configuration the first definition of each named cluster, user or context wins.

The fingerprint covers the paths and bytes of the configuration files read. External credential contents are outside that fingerprint. CA, client certificate, key and token file paths are resolved relative to the defining file. An exec command containing a directory separator is resolved there too.

Preview only enumerates candidates. Activate a trusted context explicitly before using [KubeAuth](../../../src/Forehold.Clusters/KubeAuth.cs) and [KubeTransport](../../../src/Forehold.Clusters/KubeTransport.cs). They handle inline and file credentials, host exec plugins, TLS and proxy configuration. Keep credentials and plugin output out of task history.
