#!/usr/bin/env python3
"""Render the installer's systemd units without installing or starting services."""
import configparser
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

REPO = Path(__file__).resolve().parents[2]


class ServiceUnitConfig(unittest.TestCase):
    def test_native_units_keep_recovery_and_enable_journal_logging(self):
        installer = (REPO / 'install.sh').read_text()
        with tempfile.TemporaryDirectory(prefix='quasar-unit-config-') as directory:
            root = Path(directory)
            for suffix in ('.service', '-updater.service'):
                # Use the installer's actual heredoc, including its substitutions.
                marker = f'cat > "$scope_dir/$SERVICE_NAME{suffix}" <<EOF\n'
                template = installer.split(marker, 1)[1].split('\nEOF', 1)[0]
                script = 'cat <<EOF\n' + template + '\nEOF\n'
                environment = dict(unit_install=str(root), unit_metadata=str(root / 'service-installation.json'),
                                   main_account='', updater_account='', SERVICE_NAME='quasar-fixture',
                                   CLUSTERS_UNIT='quasar-fixture-clusters.service', scope_dir=directory, INSTALL_MODE='user')
                result = subprocess.run(['bash'], input=script, env=environment, text=True,
                                        capture_output=True, check=True)
                path = root / ('quasar-fixture' + suffix)
                path.write_text(result.stdout)
                config = configparser.ConfigParser(interpolation=None, strict=False)
                config.read_string(re.sub(r'^Environment=.*\n', '', result.stdout, flags=re.MULTILINE))
                self.assertEqual('on-failure', config['Service']['Restart'])
                if suffix == '.service':
                    self.assertEqual('process', config['Service']['KillMode'])
                    self.assertEqual('journal', config['Service']['StandardOutput'])
                    self.assertEqual('journal', config['Service']['StandardError'])
                    self.assertEqual(1, result.stdout.count('Environment="QUASAR_CONSOLE_LOGGING=true"'))
                    # SE-2302: temp and the single-file extraction on disk under the install, not in /tmp.
                    self.assertEqual(1, result.stdout.count(f'Environment="TMPDIR={root}/tmp"'))
                    self.assertEqual(1, result.stdout.count(f'Environment="DOTNET_BUNDLE_EXTRACT_BASE_DIR={root}/.net"'))
                    self.assertTrue(config['Service']['ExecStart'].endswith('serve --service'))
                else:
                    self.assertNotIn('QUASAR_CONSOLE_LOGGING', result.stdout)
            if shutil.which('systemd-analyze'):
                subprocess.run(['systemd-analyze', 'verify', '--man=no',
                                str(root / 'quasar-fixture.service'), str(root / 'quasar-fixture-updater.service')],
                               text=True, capture_output=True, check=True)

    def test_needrestart_override_excludes_only_the_quasar_units(self):
        installer = (REPO / 'install.sh').read_text()
        # Use the installer's actual heredoc, including its substitutions.
        marker = 'cat > "$path" <<EOF\n# Written by the Quasar installer: needrestart'
        template = '# Written by the Quasar installer: needrestart' + installer.split(marker, 1)[1].split('\nEOF', 1)[0]
        result = subprocess.run(['bash'], input='cat <<EOF\n' + template + '\nEOF\n', env={'SERVICE_NAME': 'quasar.x'},
                                text=True, capture_output=True, check=True)
        if not shutil.which('perl'):
            self.skipTest('needrestart configuration is Perl; perl is not installed')
        with tempfile.NamedTemporaryFile('w', suffix='.conf') as conf:
            conf.write(result.stdout)
            conf.flush()
            # needrestart loads conf.d files with `do` and matches unit names against override_rc's keys.
            check = ('our %nrconf; do $ARGV[0]; die $@ if $@; my %rc = %{$nrconf{override_rc}};'
                     'for my $unit (@ARGV[1..$#ARGV]) { my @hit = grep { $unit =~ /$_/ && !$rc{$_} } keys %rc;'
                     'print "$unit=", (@hit ? "kept" : "restarted"), "\\n" }')
            units = ['quasar.x.service', 'quasar.x-updater.service', 'quasar.x-clusters.service',
                     'quasarxx.service', 'quasar.x2.service', 'other-quasar.x.service', 'dbus.service']
            output = subprocess.run(['perl', '-e', check, conf.name, *units],
                                    text=True, capture_output=True, check=True).stdout.split()
        self.assertEqual(['quasar.x.service=kept', 'quasar.x-updater.service=kept', 'quasar.x-clusters.service=kept',
                          'quasarxx.service=restarted', 'quasar.x2.service=restarted',
                          'other-quasar.x.service=restarted', 'dbus.service=restarted'], output)


if __name__ == '__main__':
    unittest.main()
