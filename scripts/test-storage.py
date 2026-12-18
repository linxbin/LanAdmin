import json, sqlite3, subprocess, tempfile, time, urllib.request, urllib.error, shutil, socket
from pathlib import Path
from contextlib import contextmanager, closing

with tempfile.TemporaryDirectory() as tmp:
    base = Path(tmp).resolve()
    app = base/'app'
    shutil.copytree('src/LanAdmin.Server/bin/Debug/net8.0-windows', app, ignore=shutil.ignore_patterns('data','*.db*','logs'))
    with socket.socket() as s:
        s.bind(('127.0.0.1',0))
        url = 'http://127.0.0.1:'+str(s.getsockname()[1])
    root = base/'storage'
    cmd = [str(app/'LanAdmin.Server.exe'), '--Database:StorageRoot',str(root),'--Kestrel:Endpoints:Http:Url',url]
    def api(action=None, browser=False, **kwargs):
        headers = {'Content-Type':'application/json'}
        if browser: headers['Origin'] = 'https://example.invalid'
        req = urllib.request.Request(url+'/api/storage',json.dumps(dict(action=action,**kwargs)).encode() if action else None,headers)
        with urllib.request.urlopen(req,timeout=10) as r:
            return json.loads(r.read() or b'null')
    def counts():
        with closing(sqlite3.connect(api()['settings']['database'])) as con:
            return con.execute("select (select count(*) from PrintAuditRecords), (select count(*) from DeviceEvents)").fetchone()
    @contextmanager
    def server():
        proc = subprocess.Popen(cmd,cwd=app,stdout=subprocess.DEVNULL)
        try:
            for _ in range(100):
                assert proc.poll() is None
                try: api(browser=True)
                except urllib.error.HTTPError as e:
                    assert e.code==403
                    break
                except urllib.error.URLError: time.sleep(.1)
            else: raise AssertionError('startup')
            yield
        finally:
            if proc.poll() is None: proc.kill()
            proc.wait()
    with server():
        db = Path(api()['settings']['database'])
    legacy = app/'data'/'lanadmin.db'
    legacy.parent.mkdir()
    db.rename(legacy)
    (root/'storage.json').unlink()
    with closing(sqlite3.connect(legacy)) as con:
        con.execute("insert into PrintAuditRecords values ('one','a','','',1,'p','u','','','2025-01-01T01:00:00Z',1,1,1,'',0,0,0,0,0)")
        con.execute("insert into DeviceEvents values (1,'a',1,'test','2020-01-01T00:00:00Z')")
        con.commit()
    with server():
        assert counts()==(1,1) and legacy.exists()
        api('manual')
        before=api()
        backup=before['backups'][0]['name']
        old=Path(before['settings']['backupDirectory'])
        folder=base/'backup-new'
        folder.mkdir()
        conflict=folder/before['backups'][-1]['name']
        conflict.write_bytes(b'keep')
        try: api('backupFolder',target=str(folder))
        except urllib.error.HTTPError as e: assert e.code==400
        else: raise AssertionError('backup conflict')
        assert conflict.read_bytes()==b'keep' and not (folder/backup).exists()
        assert api()['settings']==before['settings'] and (old/backup).exists()
        conflict.unlink()
        api('backupFolder',target=str(folder))
        assert api()['backups']==before['backups'] and not (old/backup).exists()
        api('delete',target=conflict.name)
        assert not conflict.exists() and (folder/backup).exists()
        assert api()['history'][0]['type']=='删除备份'
        try: api('delete',target='../storage/storage.json')
        except urllib.error.HTTPError as e: assert e.code==400
        else: raise AssertionError('invalid backup name')
        api('move',target=str(base/'new'))
        new=Path(api()['settings']['database'])
        assert new.parent==base/'new' and db.exists()
        try: api('move',target=str(db.parent))
        except urllib.error.HTTPError as e: assert e.code==400
        else: raise AssertionError('overwrite')
        assert Path(api()['settings']['database'])==new
        with closing(sqlite3.connect(new)) as con:
            con.execute('delete from PrintAuditRecords')
            con.execute('delete from DeviceEvents')
            con.commit()
        assert counts()==(0,0)
        api('restore',target=backup)
        assert counts()==(1,1)
        cfg=api()['settings']
        cfg.update(time='00:00',keepDays=20)
        api('settings',settings=cfg)
        for _ in range(75):
            if any(f['name'].endswith('-auto.db') for f in api()['backups']): break
            time.sleep(1)
        else: raise AssertionError('scheduled backup')
    subprocess.run(cmd+['--backup-uninstall'],cwd=app,check=True,stdout=subprocess.DEVNULL)
    with server():
        status=api()
        assert counts()==(1,1) and status['settings']==cfg and status['backups'][0]['name'].endswith('-uninstall.db')
    print('Storage integration passed')
