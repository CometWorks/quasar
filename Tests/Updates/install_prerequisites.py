#!/usr/bin/env python3
"""DIS-0200: install.sh's prerequisite checks, messages and private .NET runtime.

Runs a copy of install.sh whose system paths point into a temporary folder, with only fake package
managers, downloads and service commands on PATH. Nothing outside the temporary folder is touched.
"""
import getpass
import hashlib
import os
from pathlib import Path
import pty
import re
import shutil
import subprocess
import tarfile
import tempfile
import unittest

REPO = Path(__file__).resolve().parents[2]
TOOLS = ('awk bash basename cat chmod chown cp cut dirname find grep gzip head id install ln ls mkdir mktemp mv '
         'realpath rm sed sh sha512sum sort stat tar touch tr').split()
NET10 = ['Microsoft.NETCore.App 10.0.16', 'Microsoft.AspNetCore.App 10.0.16']
NET11 = ['Microsoft.NETCore.App 11.0.1', 'Microsoft.AspNetCore.App 11.0.1']
# What the CachyOS machine in the ticket had: the ASP.NET Core half of .NET 10 was missing.
REPORTED = ['Microsoft.AspNetCore.App 11.0.1', 'Microsoft.NETCore.App 10.0.16', 'Microsoft.NETCore.App 11.0.1']
FAILED = 'ERROR: QUASAR INSTALLATION FAILED'


@unittest.skipIf(os.geteuid() == 0, 'The user-service installer requires an unelevated user')
class Prerequisites(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="quasar prerequisites % [x] ' ")
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.package, self.install, self.home, self.bin, self.system = [
            self.root / name for name in ('package', 'install', 'home', 'bin', 'system')]
        for folder in (self.package / 'Updater', self.home, self.bin, self.system / 'certs', self.system / 'rules.d',
                       self.system / 'lib/x86_64-linux-gnu', self.root / 'repository'):
            folder.mkdir(parents=True)
        self.calls = self.root / 'calls'
        self.calls.touch()
        (self.system / 'certs/ca.pem').touch()
        (self.system / 'ld-linux.so.2').touch()
        (self.system / 'lib/x86_64-linux-gnu/libicuuc.so.76').touch()
        (self.system / 'os-release').write_text('ID=fixture\n')
        for tool in TOOLS:
            (self.bin / tool).symlink_to(shutil.which(tool))
        self.fake('getent', 'printf "%s:x:1000:1000:Test:%s:/bin/bash\\n" "$USER" "$HOME"')
        self.fake('uname', 'case "$1" in -m) echo x86_64;; *) echo Linux;; esac')
        self.fake('ldconfig', 'exit 0')
        self.fake('systemctl', 'echo "systemctl $*" >> "$CALLS"')
        self.fake('sudo', 'if [ "$1" = -n ]; then shift; fi; exec "$@"')
        self.executable(self.package / 'Quasar', '#!/bin/sh\nexit 0\n')
        self.executable(self.package / 'Updater/Quasar.Updater', '#!/bin/sh\necho "updater $1" >> "$CALLS"\n')
        (self.package / 'release.json').write_text('{"version":"1.9.0","updaterProtocol":1}')
        (self.package / 'launcher-files.txt').write_text('Quasar\nrelease.json\n')
        self.version = re.search(r'^PRIVATE_RUNTIME_VERSION="(.+)"$', (REPO / 'install.sh').read_text(), re.M)[1]
        self.private = self.install / 'ManagedRuntime/Tools/DotNetRuntime'
        self.write_installer(self.runtime_archive())

    def executable(self, path, content):
        path.write_text(content)
        path.chmod(0o755)

    def fake(self, name, body):
        self.executable(self.bin / name, '#!/bin/bash\n' + body + '\n')

    def runtime_archive(self):
        """A stand-in for Microsoft's archive, which the fake curl serves."""
        content = self.root / 'runtime'
        for framework in ('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App'):
            (content / 'shared' / framework / self.version).mkdir(parents=True)
        self.executable(content / 'dotnet', '#!/bin/sh\n' + ''.join(
            f'echo "{name} {self.version} [/private]"\n' for name in ('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')))
        archive = self.root / 'runtime.tar.gz'
        with tarfile.open(archive, 'w:gz') as output:
            output.add(content, '.')
        self.fake('curl', f'echo "curl ${{@: -1}}" >> "$CALLS"\nwhile [ "$1" != --output ]; do shift; done; cp "{archive}" "$2"')
        return hashlib.sha512(archive.read_bytes()).hexdigest()

    def write_installer(self, sha512, effective_user=None):
        text = (REPO / 'install.sh').read_text()
        for system, fixture in {'/etc/ssl/certs/': 'certs/', '/lib/ld-linux.so.2': 'ld-linux.so.2', '/etc/os-release': 'os-release',
                                '/etc/polkit-1/rules.d': 'rules.d', "'/usr/lib*/": None, "'/usr/lib/": 'lib/'}.items():
            self.assertIn(system, text)
            if fixture is None:
                text = text.replace(system, "'/nonexistent/")
                continue
            # compgen reads a pattern, so the folder must not contain pattern characters.
            link = Path('/tmp') / f'quasar-fixture-{self.root.name.rsplit(" ", 1)[1]}'
            if not link.is_symlink():
                link.symlink_to(self.system)
                self.addCleanup(link.unlink)
            text = text.replace(system, ("'" if system.startswith("'") else '') + f'{link}/{fixture}')
        text, count = re.subn(r'^(PRIVATE_RUNTIME_SHA512_X64)=".+"$', rf'\1="{sha512}"', text, flags=re.M)
        self.assertEqual(count, 1)
        if effective_user is not None:
            text = text.replace('${EUID}', str(effective_user))
        self.executable(self.package / 'install.sh', text)

    def dotnet(self, *runtimes):
        self.fake('dotnet', ''.join(f'echo "{line} [/usr/share/dotnet]"\n' for line in runtimes))

    def pacman(self, **packages):
        """Packages in the fixture repository. Installing aspnet-runtime-10.0 provides .NET 10."""
        for name, version in packages.items():
            (self.root / 'repository' / name.replace('_', '-').replace('-10-0', '-10.0')).write_text(version)
        runtimes = '\\n'.join(f'echo "{line} [/usr/share/dotnet]"' for line in NET10 + NET11)
        self.fake('pacman', f'''
if [ "$1" = -Si ]; then [ -f "{self.root}/repository/$2" ] || exit 1
  printf "Repository      : extra\\nName            : %s\\nVersion         : %s\\n" "$2" "$(cat "{self.root}/repository/$2")"; exit 0; fi
echo "pacman $*" >> "$CALLS"
case "$*" in *aspnet-runtime-10.0*) printf '#!/bin/bash\\n{runtimes}\\n' > "{self.bin}/dotnet"; chmod +x "{self.bin}/dotnet";; esac''')

    def run_installer(self, *options, answers=None):
        """answers types on a terminal; without them stdin is no terminal."""
        environment = dict(HOME=str(self.home), USER=getpass.getuser(), PATH=str(self.bin), CALLS=str(self.calls), LANG='C.UTF-8')
        command = [str(self.bin / 'bash'), str(self.package / 'install.sh'), '--no-build', '--no-enable',
                   '--install-dir', str(self.install), *options]
        controller = terminal = None
        if answers is not None:
            controller, terminal = pty.openpty()
            os.write(controller, answers.encode())
        try:
            result = subprocess.run(command, env=environment, stdin=terminal if answers is not None else subprocess.DEVNULL,
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=60)
        finally:
            if answers is not None:
                os.close(controller)
                os.close(terminal)
        self.output = result.stdout
        return result.returncode

    def assert_failed_untouched(self, *reasons):
        """The reason is in the block that ends the output, and no Quasar file or service changed."""
        self.assertEqual(self.output.count(FAILED), 1, self.output)
        last = self.output.split(FAILED, 1)[1]
        for reason in reasons:
            self.assertIn(reason, last)
        self.assertRegex(last, r'No Quasar files or services were changed\.\n=+\s*$')
        self.assertFalse(self.install.exists(), self.output)
        self.assertNotIn('systemctl', self.calls.read_text())
        self.assertNotIn('updater', self.calls.read_text())

    def test_everything_present_installs_without_noise(self):
        self.dotnet(*NET10)
        self.assertEqual(self.run_installer(), 0, self.output)
        for text in ('ERROR', 'WARNING', 'Missing:'):
            self.assertNotIn(text, self.output)
        self.assertIn(".NET:        the system's .NET 10", self.output)
        self.assertFalse(self.private.exists())

    def test_all_missing_prerequisites_are_reported_at_once(self):
        self.dotnet(*REPORTED)
        self.pacman(pacman='7.0', aspnet_runtime='11.0.1.sdk101-1')
        (self.system / 'certs/ca.pem').unlink()
        (self.system / 'ld-linux.so.2').unlink()
        (self.system / 'rules.d').rmdir()
        (self.system / 'lib/x86_64-linux-gnu/libicuuc.so.76').unlink()
        # A system install, stopped by the checks before it reaches a real system path.
        self.write_installer('0' * 128, effective_user=0)
        self.assertEqual(self.run_installer('--system', '--user', getpass.getuser(), '--yes'), 1)
        self.assert_failed_untouched(
            '.NET 10 ASP.NET Core runtime (found: Microsoft.AspNetCore.App 11.0.1, Microsoft.NETCore.App 10.0.16, Microsoft.NETCore.App 11.0.1)',
            'polkit', 'ICU', 'CA certificates', '32-bit loader',
            'pacman -S --needed polkit icu ca-certificates lib32-glibc lib32-gcc-libs', '--install-dependencies',
            'dotnet-runtime-10.0 aspnet-runtime-10.0', '--managed-runtime')
        self.assertNotIn('pacman', self.calls.read_text())

    def test_pacman_without_dotnet_10_names_the_packages_and_installs_nothing(self):
        self.dotnet(*REPORTED)
        self.pacman(pacman='7.0', aspnet_runtime='11.0.1.sdk101-1')
        for answers in (None, 'n\n'):
            self.assertEqual(self.run_installer(answers=answers), 1)
            self.assert_failed_untouched('pacman has no .NET 10 package here (aspnet-runtime is 11.0.1.sdk101-1)',
                                         'dotnet-runtime-10.0 aspnet-runtime-10.0', '--managed-runtime')
        self.assertEqual(self.calls.read_text(), '')

    def test_pacman_installs_the_versioned_package(self):
        self.dotnet(*REPORTED)
        self.pacman(pacman='7.0', aspnet_runtime='11.0.1.sdk101-1', aspnet_runtime_10_0='10.0.16.sdk116-1')
        self.assertEqual(self.run_installer('--yes'), 0, self.output)
        self.assertIn('pacman -Sy --needed --noconfirm aspnet-runtime-10.0\n', self.calls.read_text())
        self.assertFalse(self.private.exists())

    def test_pacman_plain_package_only_while_it_is_version_10(self):
        self.pacman(pacman='7.0', aspnet_runtime='10.0.9.sdk109-1')
        self.assertEqual(self.run_installer(), 1)
        self.assertIn('pacman -S --needed --noconfirm aspnet-runtime\n', self.output)
        self.assert_failed_untouched('Non-interactive terminal; refusing automatic .NET installation.')

    def test_yes_downloads_the_private_runtime_when_the_distribution_has_none(self):
        self.dotnet(*REPORTED)
        self.pacman(pacman='7.0', aspnet_runtime='11.0.1.sdk101-1')
        self.assertEqual(self.run_installer('--yes'), 0, self.output)
        calls = self.calls.read_text()
        self.assertNotIn('pacman', calls)
        self.assertIn(f'https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/{self.version}/'
                      f'aspnetcore-runtime-{self.version}-linux-x64.tar.gz', calls)
        self.assertTrue(os.access(self.private / self.version / 'dotnet', os.X_OK))
        self.assertEqual([self.version], [path.name for path in self.private.iterdir()])
        self.assertIn('private copy', self.output)
        # It stays out of the application's file list, so updates keep it.
        self.assertNotIn('DotNetRuntime', (self.install / 'launcher-files.txt').read_text())
        # The next run finds it, asks for nothing and downloads nothing.
        self.calls.write_text('')
        for options in ((), ('--managed-runtime',), ('--repair-supervision',)):
            self.assertEqual(self.run_installer(*options), 0, self.output)
        self.assertNotIn('curl', self.calls.read_text())

    def test_private_runtime_on_request(self):
        self.pacman(pacman='7.0', aspnet_runtime_10_0='10.0.16.sdk116-1')
        self.assertEqual(self.run_installer(answers='m\n'), 0, self.output)
        self.assertTrue((self.private / self.version / 'dotnet').exists())
        # --managed-runtime brings an older private copy up to the pinned version, also with the repair option.
        (self.private / self.version).rename(self.private / '10.0.1')
        self.assertEqual(self.run_installer('--repair-supervision', '--managed-runtime'), 0, self.output)
        self.assertEqual({'10.0.1', self.version}, {path.name for path in self.private.iterdir()})
        self.assertNotIn('pacman', self.calls.read_text())

    def test_system_dotnet_10_makes_the_download_unnecessary(self):
        self.dotnet(*NET10)
        self.assertEqual(self.run_installer('--managed-runtime'), 0, self.output)
        self.assertNotIn('curl', self.calls.read_text())
        self.assertFalse(self.private.exists())

    def test_wrong_checksum_or_failed_download_stops_before_any_change(self):
        self.write_installer('0' * 128)
        self.assertEqual(self.run_installer('--managed-runtime'), 1)
        self.assert_failed_untouched('failed SHA-512 verification')
        self.fake('curl', 'echo "curl: (22) 404" >&2; exit 22')
        self.assertEqual(self.run_installer('--managed-runtime'), 1)
        self.assert_failed_untouched('Could not download the private .NET runtime')

    def test_package_that_does_not_provide_dotnet_10_falls_back(self):
        self.fake('apt-cache', 'exit 0')
        self.fake('apt-get', 'echo "apt-get $*" >> "$CALLS"; [ "$1" = update ] || { echo "E: Unable to locate package" >&2; exit 100; }')
        self.assertEqual(self.run_installer(answers='y\nn\n'), 1)
        self.assertIn('apt-get install -y aspnetcore-runtime-10.0', self.calls.read_text())
        self.assert_failed_untouched('apt did not provide .NET 10 ASP.NET Core runtime', 'aspnetcore-runtime-10.0')
        self.assertEqual(self.run_installer('--yes'), 0, self.output)
        self.assertTrue((self.private / self.version / 'dotnet').exists())

    def test_dnf_without_dotnet_10(self):
        self.fake('dnf', 'echo "dnf $*" >> "$CALLS"; echo "No matching packages to list" >&2; exit 1')
        self.assertEqual(self.run_installer(), 1)
        self.assert_failed_untouched('dnf has no .NET 10 package here', 'aspnetcore-runtime-10.0')
        self.assertNotIn('install', self.calls.read_text())

    def test_source_checkout_never_offers_the_runtime_for_the_sdk(self):
        self.pacman(pacman='7.0', dotnet_sdk='11.0.1.sdk101-1', aspnet_runtime='11.0.1.sdk101-1')
        (self.package / 'Quasar').unlink()
        source = (self.package / 'install.sh').read_text()
        self.executable(self.package / 'install.sh', source.replace('SKIP_BUILD=true\n            shift', 'shift'))
        self.assertEqual(self.run_installer('--yes'), 1)
        self.assert_failed_untouched('.NET 10 SDK', 'dotnet-sdk is 11.0.1.sdk101-1', 'dotnet-sdk-10.0 aspnet-runtime-10.0')
        self.assertNotIn('--managed-runtime', self.output)

    def test_optional_gaps_install_with_the_warning_repeated_at_the_end(self):
        self.dotnet(*NET10)
        (self.system / 'ld-linux.so.2').unlink()
        self.assertEqual(self.run_installer(), 0, self.output)
        self.assertEqual(self.output.count('WARNING: Quasar can\'t download or update the Dedicated Server'), 2)
        self.assertRegex(self.output, r'32-bit loader[^=]+=+\s*$')

    def test_failure_after_the_copy_says_the_install_is_incomplete(self):
        self.dotnet(*NET10)
        self.executable(self.package / 'Updater/Quasar.Updater', '#!/bin/sh\n[ "$1" != configure ] || { echo "metadata refused" >&2; exit 3; }\n')
        self.assertEqual(self.run_installer(), 3)
        self.assertIn('The installation stopped halfway.', self.output.split(FAILED, 1)[1])


if __name__ == '__main__':
    unittest.main()
