import functools,http.server,json,os,time
from pathlib import Path
root=Path(__file__).resolve().parent
class Handler(http.server.SimpleHTTPRequestHandler):
    def log_request(self,code='-',size='-'):
        with (root/'http-requests.jsonl').open('a') as f:f.write(json.dumps({'time':time.time(),'client':self.client_address,'requestline':self.requestline,'headers':str(self.headers),'code':code,'size':size})+'\n')
server=http.server.ThreadingHTTPServer(('127.0.0.1',0),functools.partial(Handler,directory=str(root/'serve')))
(root/'server.json').write_text(json.dumps({'pid':os.getpid(),'port':server.server_address[1],'root':str(root),'start':time.time()}))
server.serve_forever()
