const login = document.getElementById('login');
const area = document.getElementById('area');
const aviso = document.getElementById('aviso');
let bloqueada = true, carregando = false, autenticado = false;
function mensagem(texto, erro = false) { aviso.textContent = texto; aviso.dataset.erro = String(erro); }
async function api(url, options = {}) {
  const r = await fetch(url, { ...options, headers: { 'Content-Type': 'application/json', 'X-BEBER-Client': 'admin' }, signal: AbortSignal.timeout(20000), cache: 'no-store' });
  const data = await r.json().catch(() => ({}));
  if (!r.ok) {
    if (r.status === 401) { autenticado = false; login.hidden = false; area.hidden = true; }
    throw new Error(data.mensagem ?? (r.status === 429 ? 'Muitas tentativas. Aguarde um minuto.' : `Operação recusada (${r.status}).`));
  }
  return data;
}
function celula(tr, texto) { const td = document.createElement('td'); td.textContent = texto; tr.append(td); return td; }
function renderPedidos(itens) {
  const tbody = document.getElementById('pedidos'); tbody.replaceChildren();
  for (const p of itens) {
    const tr = document.createElement('tr');
    celula(tr, `${p.id} (${p.origem})`);
    celula(tr, `${p.receita.wheyGramas} g de whey · ${p.receita.leiteNinhoGramas} g de Ninho · ${p.receita.aguaMl} mL`);
    celula(tr, p.estado + (p.observacao ? ` — ${p.observacao}` : ''));
    celula(tr, p.estoqueDescontado ? 'Registrada' : 'Sem baixa');
    const acao = celula(tr, '');
    if (['enviando', 'recebido', 'preparando', 'indeterminado'].includes(p.estado)) {
      const b = document.createElement('button'); b.textContent = 'Encerrar sem baixa';
      b.addEventListener('click', async () => {
        const motivo = prompt('Confira fisicamente a máquina. Por que encerrar SEM desconto? Se houve perda parcial, ajuste o estoque depois.');
        if (!motivo?.trim()) return;
        b.disabled = true;
        try { const r = await api(`/api/admin/pedidos/${p.id}/encerrar-sem-baixa`, { method: 'POST', body: JSON.stringify({ motivo }) }); mensagem(r.mensagem); await atualizar(); }
        catch (e) { mensagem(e.message, true); } finally { b.disabled = false; }
      });
      acao.append(b);
    }
    tbody.append(tr);
  }
}
function renderEstoque(itens) {
  const container = document.getElementById('reservatorios'); container.replaceChildren();
  for (const r of itens) {
    const form = document.getElementById('reservatorio-template').content.firstElementChild.cloneNode(true);
    form.querySelector('h3').textContent = r.nome;
    const texto = form.querySelector('.saldo');
    texto.textContent = `${Number(r.quantidade).toLocaleString('pt-BR')} / ${Number(r.capacidade).toLocaleString('pt-BR')} ${r.unidade}`;
    texto.classList.toggle('divergencia', r.quantidade < 0);
    form.querySelector('progress').value = r.capacidade > 0 ? Math.max(0, Math.min(100, r.quantidade / r.capacidade * 100)) : 0;
    form.elements.capacidade.value = r.capacidade;
    const atualizarCampos = () => {
      form.elements.quantidade.disabled = ['cheio', 'capacidade'].includes(form.elements.acao.value);
    };
    form.elements.acao.addEventListener('change', atualizarCampos);
    form.querySelector('button').disabled = bloqueada;
    form.addEventListener('submit', async e => {
      e.preventDefault(); if (!form.reportValidity() || bloqueada) return;
      const dados = Object.fromEntries(new FormData(form));
      if (!confirm(`Aplicar "${form.elements.acao.selectedOptions[0].textContent}" em ${r.nome}? O valor informado deve corresponder ao conteúdo físico.`)) return;
      const b = form.querySelector('button'); b.disabled = true;
      try {
        const result = await api(`/api/admin/reservatorios/${r.id}/ajustar`, { method: 'POST', body: JSON.stringify({
          acao: dados.acao, quantidade: dados.quantidade === undefined ? null : Number(dados.quantidade),
          capacidade: Number(dados.capacidade), motivo: dados.motivo
        }) });
        mensagem(result.mensagem); await atualizar();
      } catch (erro) { mensagem(erro.message + ' Confira o saldo antes de repetir.', true); b.disabled = false; }
    });
    container.append(form);
  }
}
async function atualizar() {
  if (carregando) return;
  carregando = true;
  try {
    const s = await api('/api/admin/sessao'); autenticado = true;
    login.hidden = true; area.hidden = false; document.getElementById('sessao').textContent = `Conectado como ${s.usuario}`;
    try {
      const maquina = await api('/api/maquina/status'); bloqueada = maquina.bloqueada || maquina.ocupada || maquina.sincronizacaoPendente;
      document.getElementById('maquina').textContent = maquina.motivoBloqueio ?? maquina.mensagem;
    } catch (e) { bloqueada = true; document.getElementById('maquina').textContent = e.message; }
    const [itens, pedidos, movimentos] = await Promise.all([api('/api/admin/estoque'), api('/api/admin/pedidos'), api('/api/admin/movimentacoes')]);
    renderEstoque(itens); renderPedidos(pedidos);
    const body = document.getElementById('movimentos'); body.replaceChildren();
    for (const m of movimentos) {
      const tr = document.createElement('tr');
      [m.criadoEm, m.reservatorio, m.tipo, m.quantidade, `${m.saldoAnterior} → ${m.saldoPosterior}`, `${m.motivo} (${m.operador})`].forEach(t => celula(tr, t));
      body.append(tr);
    }
  } catch (e) { mensagem(e.message, true); }
  finally { carregando = false; }
}
login.addEventListener('submit', async e => {
  e.preventDefault(); const b = login.querySelector('button'); b.disabled = true;
  try {
    await api('/api/admin/login', { method: 'POST', body: JSON.stringify({ usuario: document.getElementById('usuario').value, senha: document.getElementById('senha').value }) });
    document.getElementById('senha').value = ''; mensagem(''); await atualizar();
  } catch (e) { mensagem(e.message, true); } finally { b.disabled = false; }
});
document.getElementById('atualizar').addEventListener('click', atualizar);
document.getElementById('sair').addEventListener('click', async () => {
  try { await api('/api/admin/logout', { method: 'POST', body: '{}' }); autenticado = false; area.hidden = true; login.hidden = false; mensagem('Sessão encerrada.'); }
  catch (e) { mensagem(e.message, true); }
});
// Atualiza a mensagem sem substituir formulários que o admin está preenchendo.
setInterval(async () => {
  if (!autenticado || carregando) return;
  try {
    const s = await api('/api/maquina/status'); bloqueada = s.bloqueada || s.ocupada || s.sincronizacaoPendente;
    document.getElementById('maquina').textContent = s.motivoBloqueio ?? s.mensagem;
  } catch { bloqueada = true; }
  document.querySelectorAll('.reservatorio button').forEach(b => b.disabled = bloqueada);
}, 4000);
atualizar();
