"""离线冒烟测试。只提供原版静态文件，浏览器内用合成数据替代所有业务请求。"""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Thread
import subprocess

here = Path(__file__).resolve().parent
web = here.parents[2] / 'Server/src/Serve100.Host/GmWeb/110'
edge = r'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe'
test = r"""
<link rel="stylesheet" href="plus.css"><script src="plus.js"></script>
<script>
const roles = [1,2].map(n=>({characterId:n,name:'测试'+n,account:'模拟',job:4,level:110}));
const item = (n,kind='Weapon')=>({name:'Test武器',instanceId:n,templateId:4100+n,kind,slot:n,count:1});
const data = {
  status:{clientVersion:'110',operatorEnabled:true,serverRunning:true,token:true,databaseId:1,creditSourceIdentity:1,sourceIdentity:1},
  characters:{status:'Ready',characters:roles},
  'characters/1/inspect':{...roles[0],bagItems:[item(1)],cargoItems:[item(2),item(3)],
    specialItems:[item(4,'Pet'),item(5,'Avatar')],worn:[item(6)]},
  'characters/2/inspect':{...roles[1],bagItems:[],cargoItems:[],specialItems:[],worn:[]}
};
const calls=[];
window.fetch=async (url,options)=>{
  calls.push([url,options.method]);
  if(url.includes('items?')) return new Response(JSON.stringify({total:1,items:[{itemId:1001,name:'测试品',kind:'stackable',stackLimit:10}]}));
  if(location.search && url.endsWith('/inspect')) return new Response(JSON.stringify({error:'此账号未授权运营查询'}),{status:409});
  return new Response(JSON.stringify(data[url.split('/api/s9a1/')[1]]||{}));
};
window.addEventListener('load',async()=>{
  const $=s=>document.querySelector(s), all=s=>Array.from(document.querySelectorAll(s));
  const tick=()=>new Promise(done=>setTimeout(done,25));
  const check=(ok,msg)=>{if(!ok)throw Error(msg)};
  try {
    await tick();
    if(location.search){
      check($('.notice')?.textContent.includes('等待游戏服空闲'),'message');
      check(!$('.alert'),'stale error');
      all('nav button').find(b=>b.textContent.includes('物品发放')).click();await tick();
      $('.list button').click();await tick();
      check(all('button').some(b=>b.textContent.includes('预览邮件')&&b.disabled&&b.title.includes('启用')),'disabled');
      parent.document.title='PASS '+innerWidth+' waiting';return;
    }
    check(!$('.notice'),'live state');
    all('nav button').find(b=>b.textContent.includes('物品编辑')).click();
    await tick();
    const before=calls.length, input=$('.split input[type=search]');
    const find=async value=>{input.value=value;input.dispatchEvent(new Event('input'));await tick()};
    const links=()=>all('.gm110-matches button');
    check(input&&!links().length,'initial');
    $('.list.tall button').click(); await tick();
    await find(' tESt ');
    const bar=$('.gm110-matches');
    check(links().length===4&&links()[0].textContent.trim()==='仓库 2','counts');
    check(bar.offsetWidth>0&&bar.scrollWidth<=bar.clientWidth&&bar.getBoundingClientRect().right<=innerWidth,'layout');
    links()[0].click(); await tick();
    check(input.value===' tESt '&&all('.list.tall button').length===2&&!$('.split h4'),'keep filter and reset selection');
    await find('4105');
    check(links().length===1&&links()[0].textContent.includes('装扮'),'item id');
    links()[0].click();await tick();
    check($('.list.tall button').textContent.includes('4105')&&!links().length,'locate');
    await find('不存在');check(!links().length&&$('.gm110-matches').offsetWidth===0,'no match');
    await find('武器');check(links().length===4&&calls.length===before,'no requests');
    all('aside .role')[1].click();await tick();
    check(!links().length&&!$('.list.tall button')&&calls.length===before+1&&calls.every(x=>x[1]==='GET'),'switch role');
    parent.document.title='PASS '+innerWidth;
  } catch(e) {parent.document.title='FAIL '+e.message}
});
</script>"""
page = (web/'index.html').read_text('utf-8').replace('</body>',test+'</body>').encode()
files = {'/gm110/':page,'/gm110/?waiting':page.replace('110CN · 本机连接'.encode(),'110CN · 云服连接 · 等待空服启用角色管理'.encode())}
for root,names in [(web,['desk.css','desk.js','vue.global.prod.js','operations.js']),(here,['plus.js','plus.css'])]:
    for name in names:
        files['/gm110/'+name]=(root/name).read_bytes()

class Static(BaseHTTPRequestHandler):
    def log_message(self,*args): pass
    def do_GET(self):
        if self.path not in files:
            return self.send_error(404)
        self.send_response(200)
        self.send_header('Content-Type', {'.js':'application/javascript','.css':'text/css'}.get(Path(self.path).suffix,'text/html')+';charset=utf-8')
        self.end_headers()
        self.wfile.write(files[self.path])

with ThreadingHTTPServer(('127.0.0.1',0),Static) as server:
    Thread(target=server.serve_forever,daemon=True).start()
    for width,mode in [(1366,''),(390,''),(1366,'?waiting')]:
        # Edge 的最小窗口宽度可能大于手机宽度，使用精确尺寸的同源视口。
        files['/test']=f'<iframe src="/gm110/{mode}" width="{width}" height="850"></iframe>'.encode()
        with TemporaryDirectory(prefix='plus-test-',dir=here,ignore_cleanup_errors=True) as profile:
            result = subprocess.run([edge,'--headless','--disable-gpu','--no-first-run','--disable-background-networking',
                '--disable-sync','--disable-extensions','--host-resolver-rules=MAP * ~NOTFOUND, EXCLUDE 127.0.0.1',
                '--no-default-browser-check','--user-data-dir='+profile,'--window-size=1440,950',
                '--virtual-time-budget=3000','--dump-dom',f'http://127.0.0.1:{server.server_port}/test'],
                capture_output=True,timeout=30)
            title=result.stdout.decode('utf-8','replace').partition('<title>')[2].partition('</title>')[0]
            print(title or f'Edge exit={result.returncode}, bytes={len(result.stdout)}')
            if result.returncode or title!=f'PASS {width}'+(' waiting' if mode else ''):
                server.shutdown()
                raise SystemExit(1)
    server.shutdown()
