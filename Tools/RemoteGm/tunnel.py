"""定级：一级。桌面进程独占SSH通道；stdin关闭即正常回收，不杀其它隧道。"""
from pathlib import Path
import argparse,json,hashlib,paramiko,threading,socketserver,select,sys,logging
logging.getLogger('paramiko.transport').setLevel(logging.CRITICAL)
parser=argparse.ArgumentParser();parser.add_argument('--profile',required=True);args=parser.parse_args()
profile=json.loads(Path(args.profile).read_text(encoding='utf-8-sig'))
creds=json.loads(Path(profile['SshCredentialFile']).read_text(encoding='utf-8-sig'))
assert creds['host']=='103.236.89.231' and int(creds['port'])==43660
class PinnedKey(paramiko.MissingHostKeyPolicy):
 def missing_host_key(self,client,hostname,key):
  if hashlib.sha256(key.asbytes()).hexdigest()!=profile['SshHostKeySha256']:raise paramiko.SSHException('Host key mismatch')
ssh=paramiko.SSHClient();ssh.set_missing_host_key_policy(PinnedKey());stop=threading.Event();server=None
try:
 ssh.connect(creds['host'],port=int(creds['port']),username=creds['username'],password=creds['password'],timeout=12,auth_timeout=12,banner_timeout=12,look_for_keys=False,allow_agent=False)
 transport=ssh.get_transport();transport.set_keepalive(15)
 class Handler(socketserver.BaseRequestHandler):
  def handle(self):
   channel=None
   try:
    channel=transport.open_channel('direct-tcpip',('127.0.0.1',5053),self.request.getpeername(),timeout=8)
    if channel is None:return
    while not stop.is_set():
     readable,_,_=select.select([self.request,channel],[],[],0.25)
     for source in readable:
      data=source.recv(65536)
      if not data:return
      (channel if source is self.request else self.request).sendall(data)
   except (OSError,paramiko.SSHException):pass
   finally:
    if channel:channel.close()
 class Forwarder(socketserver.ThreadingTCPServer):
  daemon_threads=True
  allow_reuse_address=False
 server=Forwarder(('127.0.0.1',0),Handler)
 def stdin_watch():
  sys.stdin.buffer.read(1);stop.set();server.shutdown()
 def transport_watch():
  while not stop.wait(0.5):
   if not transport.is_active():stop.set();server.shutdown();return
 threading.Thread(target=stdin_watch,daemon=True).start();threading.Thread(target=transport_watch,daemon=True).start()
 print(json.dumps({'ready':True,'url':'http://127.0.0.1:'+str(server.server_address[1])+'/'}),flush=True)
 server.serve_forever(poll_interval=0.25)
except Exception:
 print(json.dumps({'ready':False,'error':'Private connection failed'}),flush=True);sys.exit(1)
finally:
 stop.set()
 if server:server.server_close()
 ssh.close()
