# Releasing

Releases are built entirely by GitHub Actions (`.github/workflows/build.yml`), from the tagged
commit, on GitHub's Windows runners. Nothing is built on a developer machine.

```powershell
git tag v1.2.3
```

```powershell
git push origin v1.2.3
```

The tag triggers the same jobs as every push: driver, .NET build and tests, and the MSI. After
that, a `release` job:

1. writes `SHA256SUMS.txt`;
2. records a **build provenance attestation** for every file. This is a signed statement, logged in
   the public Sigstore transparency log, that the file was produced by this workflow from this
   commit. Anyone can check it:
   `gh attestation verify VirtualSerial-1.2.3-x64.msi --repo mrkaras/Virtual-Serial-ports`;
3. creates the GitHub release with the MSI, a portable zip and the checksums. The notes come from
   `docs/releases/v1.2.3.md` if that file exists, and are generated from commits otherwise. A tag
   with a suffix, such as `v1.3.0-beta.1`, is published as a pre-release.

Change `<Version>` in `Directory.Build.props` to match. Untagged CI builds are versioned
`<Version>-ci.<run number>`.

## Code signing

The MSI and executables are **not Authenticode-signed** yet, so SmartScreen shows "unknown
publisher". Signing needs a certificate from a provider, and several of them will only sign
output that comes from an automated, public build like this one. That rule is real and common for
free open-source signing:

- **[SignPath Foundation](https://signpath.org)**: free certificates for open-source projects.
  You apply with the repository. Signing then runs from the workflow through
  `signpath/github-action-submit-signing-request`. SignPath checks that the artifact came from
  this repository's GitHub Actions build before signing it. This is the usual route for a
  project like this one.
- **Azure Trusted Signing** (Microsoft): a low-cost monthly subscription, with identity
  validation. The workflow signs through `azure/trusted-signing-action`.
- **A conventional OV/EV certificate** kept in a cloud HSM (DigiCert KeyLocker, SSL.com eSigner,
  Certum): signed from CI with the vendor's tool.

Whichever you choose, signing goes into the `installer` job at the marked step:

1. sign `artifacts/app/*.exe` before the MSI is built;
2. sign the MSI after it is built.

Credentials go in repository secrets.

### The driver

Signing the MSI does not sign the driver for every machine. Windows only trusts a driver package
signed by Microsoft. For that you submit the package to the
[Hardware Dev Center](https://learn.microsoft.com/windows-hardware/drivers/dashboard/) for
**attestation signing**. That needs an EV code-signing certificate on the Partner Center account,
and it can be automated from CI with the Hardware submission API. Until then the installer signs
the driver on each computer with a local certificate (see [DRIVER.md](DRIVER.md)).
