/* 连接字符串表单弹窗（独立模块，挂 window.adminConnectionForm）。
   负责：按数据库类型把连接串拆成字段（字段定义由服务端下发，这里只做通用渲染，不写死类型知识），
         表单没覆盖的其余关键字在「其他参数」里逐行编辑，字段变更后实时拼回「预览」，
         可先用预览的串测试连接，确定时把生成的串交还给调用方。
   数据流：POST /admin/api/connection-string/parse（拆开）→ 字段与其他参数编辑
           → POST /admin/api/connection-string/build（预览）→ 可选 POST /admin/api/test-connection → 确定。
   对外接口：open({ databaseType, connectionString }) → Promise<string | null>
     确定且有变化 → 要写回的串；未修改或取消 → null。
     弹窗自己不碰页面上的原文框、不落盘：写回与保存由调用方走原有流程。 */
(function () {
  // 标题旁的类型文案，与页面「数据库类型」下拉的选项文案一致
  const TYPE_LABELS = {
    sqlserver: 'SqlServer',
    mysql: 'MySQL',
    oracle: 'Oracle',
    postgresql: 'PostgreSQL'
  };

  let el = null; // mount 后填充
  let session = null; // 每次 open 新建；关闭后保留，供迟到的响应识别「弹窗已被重新打开」

  function template() {
    return `
      <dialog id="connectionFormDialog" class="dialog conn-form-dialog" aria-labelledby="connectionFormTitle">
        <div class="dialog-body">
          <div class="card-title">
            <div>
              <h2 id="connectionFormTitle">编辑连接字符串<span id="connectionFormType" class="eyebrow"></span></h2>
            </div>
          </div>
          <div id="connectionFormNotice" class="warning inline hidden" role="status"></div>
          <div id="connectionFormFields" class="conn-form-grid"></div>
          <details id="connectionFormOthers" class="conn-form-others" open>
            <summary id="connectionFormOthersSummary">其他参数（0）</summary>
            <table class="conn-form-others-table">
              <thead>
                <tr><th>关键字</th><th>值</th><th></th></tr>
              </thead>
              <tbody id="connectionFormOthersBody"></tbody>
            </table>
            <button id="connectionFormAddOther" type="button" class="button ghost">添加参数</button>
          </details>
          <label class="conn-form-preview">
            <span>预览</span>
            <textarea id="connectionFormPreview" rows="2" readonly spellcheck="false"></textarea>
          </label>
          <div id="connectionFormTest" class="connection-test hidden" role="status"></div>
          <div class="dialog-actions">
            <button id="connectionFormTestBtn" type="button" class="button secondary">测试连接</button>
            <button id="connectionFormCancelBtn" type="button" class="button secondary">取消</button>
            <button id="connectionFormOkBtn" type="button" class="button primary">确定</button>
          </div>
        </div>
      </dialog>
    `;
  }

  function collectElements(root) {
    const ids = [
      'connectionFormDialog', 'connectionFormTitle', 'connectionFormType', 'connectionFormNotice',
      'connectionFormFields', 'connectionFormOthers', 'connectionFormOthersSummary', 'connectionFormOthersBody',
      'connectionFormAddOther', 'connectionFormPreview', 'connectionFormTest',
      'connectionFormTestBtn', 'connectionFormCancelBtn', 'connectionFormOkBtn'
    ];
    const refs = {};
    for (const id of ids) {
      refs[id] = root.getElementById(id);
    }
    return refs;
  }

  /** 首次 open 时把弹窗挂到 body、收集元素并绑定事件（幂等）。 */
  function mount() {
    if (el) {
      return;
    }
    document.body.insertAdjacentHTML('beforeend', template());
    el = collectElements(document);
    bindEvents();
  }

  /**
   * 打开弹窗。弹窗已打开时直接返回 null（不叠加第二个）。
   * @returns {Promise<string|null>} 确定且有变化 → 要写回的串；未修改或取消 → null
   */
  function open(options) {
    mount();
    if (el.connectionFormDialog.open) {
      return Promise.resolve(null);
    }

    el.connectionFormType.textContent = TYPE_LABELS[options.databaseType] || options.databaseType;
    // 每次打开都换一个 session：上一次打开迟到的响应因对象不同而被丢弃
    session = {
      databaseType: options.databaseType,
      fields: null,
      baseline: null,
      parseNotice: null,
      buildError: null,
      preview: '',
      previewOk: false,
      buildToken: 0,
      testToken: 0,
      testing: false,
      applying: false,
      resolve: null,
      settled: false
    };
    el.connectionFormFields.innerHTML = '';
    el.connectionFormOthersBody.innerHTML = '';
    updateOthersSummary();
    el.connectionFormPreview.value = '';
    el.connectionFormTest.className = 'connection-test hidden';
    renderNotice();
    setButtons(false, false);

    return new Promise(resolve => {
      session.resolve = resolve;
      el.connectionFormDialog.showModal();
      load(options.databaseType, options.connectionString);
    });
  }

  /** 调解析接口：拆开原文 → 渲染字段与其他参数 → 记基线。解析失败不记基线，原文不会被当成「没有修改」。 */
  async function load(databaseType, raw) {
    const current = session;
    try {
      const data = await window.adminApi.requestJson('/admin/api/connection-string/parse', {
        method: 'POST',
        body: JSON.stringify({ databaseType, connectionString: raw })
      });
      if (current !== session) {
        return;
      }
      current.fields = data.fields || [];
      renderFields(current.fields, data.values || {});
      renderOthers(data.others || []);
      if (data.parseError) {
        current.parseNotice = data.parseError;
      } else {
        current.baseline = { values: data.values, othersJson: JSON.stringify(data.others) };
      }
    } catch (error) {
      // 解析请求本身失败（网络、500）：字段不渲染，原因行内显示
      if (current !== session) {
        return;
      }
      current.fields = null;
      current.parseNotice = error.message;
    }

    renderNotice();
    refreshPreview();
  }

  /** 按字段定义顺序渲染成两列网格。值一律用属性赋值，不拼进 HTML 字符串。 */
  function renderFields(fields, values) {
    el.connectionFormFields.innerHTML = '';
    for (const field of fields) {
      const label = document.createElement('label');
      label.className = 'conn-form-field';
      label.dataset.key = field.key;

      const title = document.createElement('span');
      title.textContent = field.label;
      label.appendChild(title);

      const value = values[field.key] ?? '';
      if (field.control === 'password') {
        const wrapper = document.createElement('div');
        wrapper.className = 'conn-form-password';
        const input = document.createElement('input');
        input.type = 'password';
        // 防止浏览器把保存过的登录密码自动填进来
        input.autocomplete = 'new-password';
        input.spellcheck = false;
        input.value = value;
        const reveal = document.createElement('button');
        reveal.type = 'button';
        reveal.className = 'button ghost conn-form-reveal';
        reveal.dataset.action = 'toggle-password';
        reveal.textContent = '显示';
        wrapper.append(input, reveal);
        label.appendChild(wrapper);
      } else if (field.control === 'select') {
        const select = document.createElement('select');
        for (const option of field.options || []) {
          const item = document.createElement('option');
          item.value = option.value;
          item.textContent = option.label;
          item.selected = option.value === value;
          select.appendChild(item);
        }
        // 值不在选项里时停在首项（都是「默认（不写）」或账号密码），不留空白
        if (select.selectedIndex < 0) {
          select.options[0].selected = true;
        }
        label.appendChild(select);
      } else {
        const input = document.createElement('input');
        input.type = field.control === 'number' ? 'number' : 'text';
        input.autocomplete = 'off';
        input.spellcheck = false;
        input.placeholder = field.placeholder || '';
        input.value = value;
        label.appendChild(input);
      }

      if (field.hint) {
        const hint = document.createElement('small');
        hint.className = 'muted';
        hint.textContent = field.hint;
        label.appendChild(hint);
      }

      el.connectionFormFields.appendChild(label);
    }
  }

  /** 渲染其他参数：原串里表单没覆盖到的关键字，每个一行，保证不丢。 */
  function renderOthers(others) {
    el.connectionFormOthersBody.innerHTML = '';
    for (const other of others) {
      addOtherRow(other.key, other.value);
    }
  }

  /** 追加一行其他参数（关键字输入框 + 值输入框 + 删除），返回该行。 */
  function addOtherRow(key = '', value = '') {
    const row = document.createElement('tr');

    const makeInput = (className, ariaLabel, text) => {
      const input = document.createElement('input');
      input.type = 'text';
      input.className = className;
      input.autocomplete = 'off';
      input.spellcheck = false;
      input.setAttribute('aria-label', ariaLabel);
      input.value = text;
      return input;
    };
    const keyCell = document.createElement('td');
    keyCell.appendChild(makeInput('conn-other-key', '关键字', key));
    const valueCell = document.createElement('td');
    valueCell.appendChild(makeInput('conn-other-value', '值', value));

    const deleteButton = document.createElement('button');
    deleteButton.type = 'button';
    deleteButton.className = 'button danger subtle row-action';
    deleteButton.dataset.action = 'delete-other';
    deleteButton.textContent = '删除';
    const actionCell = document.createElement('td');
    actionCell.appendChild(deleteButton);

    row.append(keyCell, valueCell, actionCell);
    el.connectionFormOthersBody.appendChild(row);
    updateOthersSummary();
    return row;
  }

  function updateOthersSummary() {
    el.connectionFormOthersSummary.textContent = `其他参数（${el.connectionFormOthersBody.rows.length}）`;
  }

  /** 按字段顺序取各控件的当前值（渲染顺序即字段定义顺序）。 */
  function collectValues() {
    const values = {};
    for (const fieldLabel of el.connectionFormFields.children) {
      const control = fieldLabel.querySelector('input, select');
      values[fieldLabel.dataset.key] = control.value;
    }
    return values;
  }

  /** 逐行取其他参数：关键字去首尾空白，值原样；关键字和值都为空的行跳过。 */
  function collectOthers() {
    const others = [];
    for (const row of el.connectionFormOthersBody.rows) {
      const key = row.querySelector('.conn-other-key').value.trim();
      const value = row.querySelector('.conn-other-value').value;
      if (key === '' && value === '') {
        continue;
      }
      others.push({ key, value });
    }
    return others;
  }

  /** 字段或其他参数变更后重新拼回预览。串变了，旧的测试结果作废。 */
  async function refreshPreview() {
    const current = session;
    const myToken = ++current.buildToken;
    current.testToken += 1;
    el.connectionFormTest.className = 'connection-test hidden';
    setButtons(false, false);
    try {
      const data = await window.adminApi.requestJson('/admin/api/connection-string/build', {
        method: 'POST',
        body: JSON.stringify({
          databaseType: current.databaseType,
          values: collectValues(),
          others: collectOthers()
        })
      });
      if (current !== session || myToken !== current.buildToken) {
        return; // 期间又改过字段或弹窗被重新打开：过期响应丢弃
      }
      current.preview = data.connectionString;
      current.previewOk = true;
      current.buildError = null;
      el.connectionFormPreview.value = current.preview;
      // 字段已渲染出来就可以确定；解析请求本身失败、字段没渲染出来时「确定」保持禁用
      setButtons(current.fields !== null, true);
    } catch (error) {
      if (current !== session || myToken !== current.buildToken) {
        return;
      }
      current.previewOk = false;
      current.buildError = '无法生成连接字符串：' + error.message;
      setButtons(false, false);
    }
    renderNotice();
  }

  /** 用预览的串测试连接。期间字段又改过（testToken 变了）或弹窗已关闭时，结果不再展示。 */
  async function runTest() {
    if (!session.previewOk || session.testing) {
      return;
    }
    const current = session;
    const myToken = ++current.testToken;
    const result = el.connectionFormTest;
    current.testing = true;
    el.connectionFormTestBtn.disabled = true;
    result.className = 'connection-test pending';
    result.textContent = '正在测试连接…';

    const show = (state, text) => {
      if (myToken !== current.testToken || current.settled) {
        return;
      }
      result.className = 'connection-test ' + state;
      result.textContent = text;
    };

    try {
      const data = await window.adminApi.requestJson('/admin/api/test-connection', {
        method: 'POST',
        body: JSON.stringify({
          databaseType: current.databaseType,
          connectionString: current.preview,
          timeoutSeconds: 5
        })
      });
      if (data.success) {
        show('ok', `连接成功（耗时 ${data.elapsedMs} ms）`);
      } else {
        show('fail', '连接失败' + (data.error ? `：${data.error}` : ''));
      }
    } catch (error) {
      show('fail', `测试失败：${error.message}`);
    } finally {
      current.testing = false;
      // 期间字段又改过：按钮状态交给那次刷新处理，这里不动
      if (myToken === current.testToken && !current.settled) {
        el.connectionFormTestBtn.disabled = false;
      }
    }
  }

  /** 当前字段与其他参数是否与打开时一致（解析失败时没有基线，一律视为有变化）。 */
  function isUnchanged() {
    if (!session.baseline) {
      return false;
    }
    const values = collectValues();
    const valuesUnchanged = Object.keys(values).every(key => values[key] === (session.baseline.values[key] ?? ''));
    return valuesUnchanged && JSON.stringify(collectOthers()) === session.baseline.othersJson;
  }

  /**
   * 「确定」：生成失败时不可点；解析失败时表单是空白的，直接确定会把无法拆开的原文整条换掉，先二次确认；
   * 没有修改就关闭并提示，否则把预览的串交还调用方。
   */
  async function apply() {
    if (!session.previewOk || session.applying) {
      return;
    }
    const current = session;

    if (current.parseNotice) {
      current.applying = true;
      let confirmed = false;
      try {
        confirmed = await window.adminUi.confirmAction('替换原文', '将用表单内容替换原文框里的连接串，是否继续？', '替换');
      } finally {
        current.applying = false;
      }
      if (!confirmed || current.settled) {
        return;
      }
    } else if (isUnchanged()) {
      // toast 在弹窗后面，必须先关弹窗再提示
      close(null);
      window.adminUi.showToast('没有修改，原文未变');
      return;
    }

    close(current.preview);
  }

  /** 关闭弹窗并结束 open 返回的 Promise；重复调用（如取消后再触发 close 事件）直接忽略。 */
  function close(result) {
    if (!session || session.settled) {
      return;
    }
    session.settled = true;
    el.connectionFormDialog.close();
    session.resolve(result);
  }

  /** 提示区：生成错误优先；其次是解析失败原因与引导（提醒确定会替换原文）；都没有则隐藏。 */
  function renderNotice() {
    let message = null;
    if (session.buildError) {
      message = session.buildError;
    } else if (session.parseNotice) {
      const typeLabel = TYPE_LABELS[session.databaseType] || session.databaseType;
      message = '这条连接串无法按 ' + typeLabel + ' 拆成表单（' + session.parseNotice
        + '）。可以直接在原文框里修改；继续使用表单会替换原文。';
    }
    el.connectionFormNotice.textContent = message || '';
    el.connectionFormNotice.classList.toggle('hidden', message === null);
  }

  /** 底部按钮可用状态（请求进行中、生成失败时禁用）。 */
  function setButtons(okEnabled, testEnabled) {
    el.connectionFormOkBtn.disabled = !okEnabled;
    el.connectionFormTestBtn.disabled = !testEnabled;
  }

  function bindEvents() {
    el.connectionFormFields.addEventListener('change', () => refreshPreview());
    el.connectionFormFields.addEventListener('click', event => {
      const button = event.target.closest('[data-action="toggle-password"]');
      if (!button) {
        return;
      }
      const input = button.parentElement.querySelector('input');
      const reveal = input.type === 'password';
      input.type = reveal ? 'text' : 'password';
      button.textContent = reveal ? '隐藏' : '显示';
    });

    el.connectionFormOthersBody.addEventListener('change', () => refreshPreview());
    el.connectionFormOthersBody.addEventListener('click', event => {
      const button = event.target.closest('[data-action="delete-other"]');
      if (!button) {
        return;
      }
      button.closest('tr').remove();
      updateOthersSummary();
      refreshPreview();
    });
    el.connectionFormAddOther.addEventListener('click', () => {
      addOtherRow().querySelector('.conn-other-key').focus();
    });

    el.connectionFormTestBtn.addEventListener('click', runTest);
    el.connectionFormCancelBtn.addEventListener('click', () => close(null));
    el.connectionFormOkBtn.addEventListener('click', apply);
    // ESC 等途径关闭弹窗：一律按取消处理，不碰原文
    el.connectionFormDialog.addEventListener('close', () => {
      if (session && !session.settled) {
        close(null);
      }
    });
  }

  window.adminConnectionForm = { open };
})();
