import argparse
import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import deploy
import remote


class DeployTests(unittest.TestCase):
    def test_embeddings_url_requires_private_inference_configuration(self):
        req = {'action': 'preflight', 'name': 'test', 'port': 18090, 'listen': '127.0.0.1',
               'path_base': '', 'profile': 'current', 'embeddings_url': 'http://embeddings:8091'}
        remote.validate(req)
        for value in ['file:///tmp/model', 'http://user:secret@host', 'http://host?text=secret',
                      'http://host#fragment', '--network=host', True]:
            with self.subTest(value=value), self.assertRaises(ValueError):
                remote.validate({**req, 'embeddings_url': value})
        with self.assertRaises(ValueError):
            remote.validate({**req, 'profile': 'legacy'})

    def test_readiness_uses_explicit_backend_contract(self):
        req={'revision':'a'*40}
        self.assertTrue(remote.ready({'status':'ok','revision':'a'*40},req))
        self.assertFalse(remote.ready({'status':'ok','revision':'b'*40},req))
        self.assertFalse(remote.ready({'status':'ok','service':'messenger-backend-v2'},req))
        self.assertTrue(remote.ready({'status':'ok','service':'messenger-backend-v2'},{**req,'profile':'v2'}))
        self.assertFalse(remote.ready({'status':'ok','service':'unrelated'},{**req,'profile':'v2'}))
        self.assertTrue(remote.ready({'status':'ok','service':'messenger-backend-v2'},{**req,'profile':'current'}))
        self.assertFalse(remote.ready({'status':'ok','revision':'a'*40},{**req,'profile':'current'}))

    def test_profiles_do_not_share_database_identity(self):
        req={'repo':deploy.DEFAULT_REPO,'branch':'dev','revision':'a'*40}
        self.assertNotEqual(remote.identity(req),remote.identity({**req,'profile':'v2'}))
        self.assertNotEqual(remote.identity({**req,'profile':'current'}),remote.identity({**req,'profile':'v2'}))

    def test_ssh_key_and_host_validation(self):
        with tempfile.TemporaryDirectory() as directory:
            key=Path(directory)/'key with spaces'; key.touch()
            args=argparse.Namespace(host='alice@example.org',ssh_port=2222,key=str(key),sudo=True,ask_password=False)
            ssh=deploy.SSH(args)
            with patch('subprocess.run') as run:
                run.return_value.stdout='{}'; run.return_value.returncode=0
                ssh.call({'action':'status','name':'test'})
                self.assertIn(str(key.resolve()),run.call_args.args[0])
                self.assertIn('StrictHostKeyChecking=yes',run.call_args.args[0])
            args.host='-oProxyCommand=evil'
            with self.assertRaises(ValueError): deploy.SSH(args)

    def test_repo_rejects_secrets_and_local_transport(self):
        for value in ['file:///tmp/repo','ext::sh evil','https://user:token@host/repo','https://host/repo?secret=x']:
            with self.subTest(value=value),self.assertRaises(ValueError): deploy.repository(value)
        self.assertEqual(deploy.repository(deploy.DEFAULT_REPO),deploy.DEFAULT_REPO)
        self.assertNotEqual(deploy.instance_name('https://a/repo','dev'),deploy.instance_name('https://b/repo','dev'))

    def test_archive_rejects_escape_links_and_duplicates(self):
        for names,kind in [(['../outside'],tarfile.REGTYPE),(['/outside'],tarfile.REGTYPE),
                            (['a\\b'],tarfile.REGTYPE),(['link'],tarfile.SYMTYPE),(['link'],tarfile.LNKTYPE),(['same','same'],tarfile.REGTYPE)]:
            with self.subTest(names=names),tempfile.TemporaryDirectory() as directory:
                root=Path(directory); archive=root/'bundle.tar.gz'; output=root/'out'; output.mkdir()
                with tarfile.open(archive,'w:gz') as bundle:
                    for name in names:
                        item=tarfile.TarInfo(name); item.type=kind; bundle.addfile(item,io.BytesIO())
                with self.assertRaises(ValueError): remote.unpack(archive,output)

    def test_foreign_container_cannot_be_removed(self):
        with patch('subprocess.run') as run:
            run.return_value.returncode=0
            run.return_value.stdout=json.dumps([{'Config':{'Labels':{}},'Id':'foreign'}])
            with self.assertRaisesRegex(ValueError,'unmanaged'): remote.dispatch({'action':'remove','name':'test','purge_data':True})
            self.assertEqual(run.call_count,1)

    def test_remove_preserves_volume_until_explicit_purge(self):
        for purge in [False,True]:
            with self.subTest(purge=purge),patch.object(remote,'inspect',side_effect=[{'Id':'container-id'},{'Labels':{remote.MANAGED:'true'}}]),patch.object(remote,'docker') as docker:
                docker.return_value.stdout='messenger-deploy/test:revision\n'
                result=remote.dispatch({'action':'remove','name':'test','purge_data':purge})
                self.assertEqual(result['data_retained'],not purge)
                calls=[c.args for c in docker.call_args_list]
                self.assertEqual(any(c[:2]==('volume','rm') for c in calls),purge)

    def test_changed_revision_cannot_use_existing_volume(self):
        req={'name':'test','repo':'https://host/repo','branch':'dev','revision':'a'*40}
        with patch.object(remote,'preflight'),patch.object(remote,'inspect',return_value={'Labels':{remote.SOURCE:'different'}}),patch.object(remote,'docker') as docker:
            with self.assertRaisesRegex(ValueError,'different source/revision'): remote.deploy(req)
            docker.assert_not_called()

    def test_input_cannot_inject_docker_options(self):
        req={'action':'preflight','name':'test','port':18090,'listen':'127.0.0.1','path_base':'/api/dev'}
        remote.validate(req)
        for field,value in [('name','--privileged'),('name','../other'),('port',True),('path_base','/bad\nvalue'),('listen','host;evil'),('antiflood','true')]:
            with self.subTest(field=field),self.assertRaises(ValueError): remote.validate({**req,field:value})

    def test_upload_cleanup_bounds(self):
        for value in ['/etc/bundle.tar.gz','/tmp/messenger-deploy-x/../../bundle.tar.gz']:
            with self.assertRaises(ValueError): remote.upload_path(value)

    def test_optional_asset_source_validation(self):
        req = {'action': 'preflight', 'name': 'test', 'port': 18090, 'listen': '127.0.0.1',
               'path_base': '', 'profile': 'current'}
        remote.validate({**req, 'asset_source': 'https://assets.example.org/release/'})
        for source in ['http://assets.example.org/', 'https://user@assets.example.org/',
                       'https://assets.example.org/?token=x', 'https://assets.example.org/#v1', '\n']:
            with self.subTest(source=source), self.assertRaises(ValueError):
                remote.validate({**req, 'asset_source': source})

    def test_secret_chat_options(self):
        req = {'action': 'preflight', 'name': 'test', 'port': 18090, 'listen': '127.0.0.1',
               'path_base': '', 'profile': 'current', 'secret_chats': True, 'secret_retention_days': 30}
        remote.validate(req)
        for invalid in [{'secret_chats': 'true'}, {'secret_retention_days': True},
                        {'secret_retention_days': 0}, {'secret_retention_days': 366}, {'profile': 'legacy'}]:
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                remote.validate({**req, **invalid})

    def test_failed_readiness_removes_only_created_container_and_keeps_volume(self):
        with tempfile.TemporaryDirectory() as directory:
            archive=Path(directory)/'bundle'; archive.write_bytes(b'fake')
            req={'name':'test','repo':'https://host/repo','branch':'dev','revision':'a'*40,
                 'port':18090,'listen':'127.0.0.1','path_base':'','upload':'unused',
                 'sha256':__import__('hashlib').sha256(b'fake').hexdigest()}
            def unpack(_archive,out): (out/'REVISION').write_text('a'*40)
            with patch.object(remote,'preflight'),patch.object(remote,'inspect',return_value=None),patch.object(remote,'upload_path',return_value=archive),patch.object(remote,'unpack',side_effect=unpack),patch.object(remote,'docker') as docker,patch.object(remote,'wait_ready',side_effect=ValueError('readiness')),patch('subprocess.run'):
                docker.return_value.stdout='created-id'
                with self.assertRaisesRegex(ValueError,'readiness'): remote.deploy(req)
                calls=[c.args for c in docker.call_args_list]
                self.assertIn(('rm','-f','created-id'),calls)
                self.assertFalse(any(c[:2]==('volume','rm') for c in calls))


class PublicHttpsTests(unittest.TestCase):
    def request(self, host):
        return {'action': 'preflight', 'name': 'test', 'port': 0, 'listen': '127.0.0.1',
                'path_base': '/api/test', 'profile': 'current', 'public_host': host}

    def test_public_host_validation(self):
        for host in ['chat.example.org', '93.184.216.34', '2606:4700::1111']:
            with self.subTest(host=host):
                remote.validate(self.request(host))
        for host in ['127.0.0.1', '192.168.10.2', '::1', 'fe80::1%eth0', 'localhost',
                     'chat.internal', 'chat.example.org\nrespond 200', 'https://chat.example.org', 'chat.example.org:443']:
            with self.subTest(host=host), self.assertRaises(ValueError):
                remote.validate(self.request(host))
        with self.assertRaises(ValueError):
            remote.validate({**self.request('chat.example.org'), 'listen': '0.0.0.0'})

    def test_ip_uses_public_acme_and_handles_clients_without_sni(self):
        https = remote.public_https
        ip = https.configuration('2606:4700::1111', 53678, '/api/test')
        domain = https.configuration('chat.example.org', 53678, '/api/test')
        self.assertIn('default_sni 2606:4700::1111', ip)
        self.assertIn('https://[2606:4700::1111]', ip)
        self.assertIn('profile shortlived', ip)
        self.assertNotIn('default_sni', domain)
        self.assertIn('handle /api/test/*', domain)
        self.assertIn('reverse_proxy 127.0.0.1:53678', domain)

    def test_busy_port_rejected_before_deploy(self):
        https = remote.public_https
        with patch.object(https, 'port_available', side_effect=lambda port: port != 443):
            with self.assertRaisesRegex(ValueError, 'Busy: 443'):
                https.check('test', 'chat.example.org', lambda *_: None)

    def test_proxy_start_failure_does_not_remove_existing_certificate_volume(self):
        https = remote.public_https
        request = {**self.request('chat.example.org'), 'port': 53678}
        with patch.object(remote, 'docker') as docker:
            docker.return_value.stdout = 'new-proxy'
            def execute(*args, **kwargs):
                if args[0] == 'start':
                    raise ValueError('start failed')
                return docker.return_value
            docker.side_effect = execute
            with self.assertRaisesRegex(ValueError, 'start failed'):
                https.publish(request, docker, lambda *_: {'Labels': {https.LABEL: 'chat.example.org'}}, remote.MANAGED)
            self.assertIn(('rm', '-f', 'new-proxy'), [call.args for call in docker.call_args_list])
            self.assertNotIn(('volume', 'rm', 'messenger_https_test_certs'), [call.args for call in docker.call_args_list])


if __name__=='__main__': unittest.main()
