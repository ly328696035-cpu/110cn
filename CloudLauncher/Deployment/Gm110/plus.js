// 云服在无玩家时才切换运营策略，等待期保留只读目录。
(() => {
  'use strict';
  const app = document.querySelector('#desk[v-cloak]');
  if (!app?.querySelector('nav footer small')?.textContent.includes('等待空服')) return;
  const article = app.querySelector('main article');
  if (!article) return;
  const message = document.createElement('p');
  message.className = 'notice';
  message.setAttribute('role','status');
  message.textContent = 'GM 登录成功。正在等待游戏服空闲后启用角色管理，目前仅可查阅目录。切换完成后请重新加载整个页面。';
  article.prepend(message);
  const detail = article.querySelector('[v-if="detailError"]');
  if (detail) detail.setAttribute('v-if', "detailError && detailError !== '此账号未授权运营查询'");
  function freeze(root) {
    for (const element of root.querySelectorAll('button')) {
      const action = element.getAttribute('@click') || '';
      if (['submit', 'preview', 'resolveKit', 'resume(r)'].includes(action)) {
        element.removeAttribute(':disabled');
        element.setAttribute('disabled', '');
        element.title = '角色管理启用后请重新加载页面';
      }
    }
    for (const nested of root.querySelectorAll('template')) freeze(nested.content);
  }
  freeze(article);
})();

// 在 desk.js 延迟挂载前补充库存模板，只复用已读取的角色物品。
(() => {
  'use strict';
  const target = document.querySelector('#desk[v-cloak] template[v-else-if="target"]');
  const search = target?.content.querySelector('input[v-model="filter"]');
  if (!search || search.parentElement.querySelector('.gm110-matches')) return;

  // switchTab 会重置筛选，链接保留本次查询，不保留旧的选中物品。
  search.insertAdjacentHTML('afterend', `
    <div v-if="ins && !loading && filter.trim()" class="gm110-matches" aria-live="polite">
      <small>其他位置</small>
      <template v-for="query in [filter]">
        <template v-for="(rows,tab) in {
          '背包': ins.bagItems, '仓库': ins.cargoItems,
          '宠物': (ins.specialItems||[]).filter(x=>x.kind!=='Avatar'),
          '装扮': (ins.specialItems||[]).filter(x=>x.kind==='Avatar'),
          '已穿戴': ins.worn
        }" :key="tab">
          <template v-if="tab!==container">
            <template v-for="count in [(rows||[]).filter(x=>
              (x.name+' '+x.templateId).toLowerCase().includes(query.trim().toLowerCase())).length]">
              <button v-if="count" type="button" :disabled="busy || refreshing || !!dialog"
                @click="switchTab(tab); filter=query">{{tab}} <b>{{count}}</b></button>
            </template>
          </template>
        </template>
      </template>
    </div>`);
})();
