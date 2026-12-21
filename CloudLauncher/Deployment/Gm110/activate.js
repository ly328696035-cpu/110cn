(async function(){
 'use strict';
 const key=location.hash.slice(1);
 if (key) history.replaceState(null,'','/activate/');
 if (!key) return;
 const h=document.getElementById('heading'), p=document.getElementById('instructions');
 h.textContent='正在授权此浏览器';
 p.textContent='验证通过后将自动打开登录窗口。';
 try {
   if (!/^[a-zA-Z0-9_-]{43}$/.test(key)) throw Error();
   const res=await fetch('/activate/register',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({key}),redirect:'error',credentials:'same-origin',cache:'no-store'});
   if(res.status!==204) throw Error();
   location.replace('/gm110/');
 } catch {
   h.textContent='浏览器授权未完成';
   p.textContent='请使用管理电脑上的登录助手重新打开，或检查当前浏览器是否允许此网站使用 Cookie。';
 }
})();
