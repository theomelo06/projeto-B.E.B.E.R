const form = document.getElementById('receitaForm');
const botao = document.getElementById('preparar');
const status = document.getElementById('status');
const agua = document.getElementById('agua');
const whey = document.getElementById('whey');
const leite = document.getElementById('leiteNinho');
const seletor = document.getElementById('predefinicao');
const resumo = document.getElementById('resumoReceita');
const saldo = document.getElementById('estoqueResumo');
const antigoLiberar = document.getElementById('liberarPedido');
if (antigoLiberar) antigoLiberar.remove(); // A reconciliação agora exige administrador e registro no banco.
let receitas = [], estoque = [], online = false, bloqueada = true, enviando = false;
let geracao = 0;
let incerto = sessionStorage.getItem('beber.pedidoIncerto');
function mostrar(texto, tipo = '') { status.textContent = texto; status.dataset.tipo = tipo; }
function uuid() {
  const b = crypto.getRandomValues(new Uint8Array(16)); b[6] = (b[6] & 15) | 64; b[8] = (b[8] & 63) | 128;
  const h = [...b].map(n => n.toString(16).padStart(2, '0')).join('');
  return `${h.slice(0,8)}-${h.slice(8,12)}-${h.slice(12,16)}-${h.slice(16,20)}-${h.slice(20)}`;
}
function selecionada() {
  return receitas.find(r => r.id === Number(seletor.value)) ?? {
    wheyGramas: whey.valueAsNumber, aguaMl: agua.valueAsNumber, leiteNinhoGramas: leite.valueAsNumber,
    sabor: Number(form.querySelector('input[name="sabor"]:checked').value)
  };
}
function temEstoque() {
  if (estoque.length !== 7) return false;
  const r = selecionada();
  return [[r.sabor, r.wheyGramas], [6, r.leiteNinhoGramas], [7, r.aguaMl]]
    .every(([id, quantidade]) => quantidade === 0 || (estoque.find(e => e.id === id)?.quantidade ?? 0) >= quantidade);
}
function controles() {
  const suficiente = temEstoque();
  botao.disabled = enviando || !online || bloqueada || Boolean(incerto) || !suficiente;
  botao.textContent = enviando ? 'Enviando pedido...' : !online ? 'Máquina indisponível' :
    bloqueada || incerto ? 'Aguardando liberação da máquina' : !suficiente ? 'Estoque insuficiente' : 'Preparar bebida →';
}
function limites() {
  if (Number(seletor.value) !== 0) return;
  const ml = agua.valueAsNumber;
  if (Number.isInteger(ml) && ml >= 100 && ml <= 500) {
    whey.max = Math.min(30, Math.floor(ml / 10)); leite.max = Math.floor(ml / 5);
  }
}
function escolher() {
  const id = Number(seletor.value), r = receitas.find(r => r.id === id);
  [agua, whey, leite, ...form.querySelectorAll('input[name="sabor"]')].forEach(c => c.disabled = id !== 0);
  if (r) {
    agua.value = r.aguaMl; whey.value = r.wheyGramas; leite.value = r.leiteNinhoGramas;
    form.querySelector(`input[name="sabor"][value="${r.sabor}"]`).checked = true;
    resumo.textContent = `${r.nome}: ${r.wheyGramas} g de whey, ${r.leiteNinhoGramas} g de Ninho e ${r.aguaMl} mL de água.`;
  } else { resumo.textContent = 'Ajuste os ingredientes abaixo.'; limites(); }
  controles();
}
async function json(url, options = {}) {
  const r = await fetch(url, { ...options, signal: AbortSignal.timeout(20000), cache: 'no-store' });
  const data = await r.json().catch(() => ({}));
  if (!r.ok) { const e = new Error(data.mensagem ?? `Falha HTTP ${r.status}`); e.status = r.status; throw e; }
  return data;
}
async function acompanhar() {
  const versao = geracao;
  if (!enviando) {
    try {
      const [s, itens] = await Promise.all([json('/api/maquina/status'), json('/api/estoque')]);
      if (!enviando && versao === geracao) {
        online = true; bloqueada = s.bloqueada || s.ocupada || s.sincronizacaoPendente;
        estoque = itens;
        saldo.textContent = 'Estoque estimado — ' + itens.map(i => `${i.nome}: ${Number(i.quantidade).toLocaleString('pt-BR')} ${i.unidade}`).join(' · ');
        if (incerto && s.pedidoId === incerto) { sessionStorage.removeItem('beber.pedidoIncerto'); incerto = null; }
        mostrar(incerto ? 'Pedido sem confirmação. Solicite conferência na administração.' :
          s.motivoBloqueio ?? s.mensagem, s.estado === 'erro' || s.estado === 'indeterminado' ? 'erro' : s.estado === 'finalizado' ? 'sucesso' : '');
      }
    } catch (e) { if (!enviando && versao === geracao) { online = false; mostrar(e.message, 'erro'); } }
    controles();
  }
  setTimeout(acompanhar, 2000);
}
form.addEventListener('submit', async e => {
  e.preventDefault(); limites(); if (botao.disabled || !form.reportValidity()) return;
  const id = uuid(), predef = Number(seletor.value);
  const r = selecionada();
  const payload = predef ? { pedidoId: id } : {
    pedidoId: id, wheyGramas: r.wheyGramas, aguaMl: r.aguaMl, leiteNinhoGramas: r.leiteNinhoGramas, sabor: r.sabor
  };
  incerto = id; sessionStorage.setItem('beber.pedidoIncerto', id);
  enviando = true; geracao++; controles(); mostrar('Enviando. O estoque só será descontado ao finalizar.');
  try {
    const s = await json(predef ? `/api/receitas-predefinidas/${predef}/pedidos` : '/api/receita-personalizada', {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload)
    });
    if (s.pedidoId !== id) throw new Error('Confirmação incompatível. Consulte a administração.');
    incerto = null; sessionStorage.removeItem('beber.pedidoIncerto'); bloqueada = true;
    mostrar(s.mensagem ?? 'Pedido registrado. Aguardando conclusão da ESP.');
  } catch (erro) {
    if (erro.status === 400 || erro.status === 409) { incerto = null; sessionStorage.removeItem('beber.pedidoIncerto'); }
    mostrar(erro.message, 'erro');
  } finally { enviando = false; controles(); }
});
form.addEventListener('input', () => { limites(); controles(); });
seletor.addEventListener('change', escolher);
(async () => {
  try {
    receitas = await json('/api/receitas-predefinidas');
    for (const r of receitas) { const o = document.createElement('option'); o.value = r.id; o.textContent = r.nome; seletor.append(o); }
  } catch (e) { resumo.textContent = e.message; }
  escolher(); acompanhar();
})();
