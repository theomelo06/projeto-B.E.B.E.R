using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace BEBER.Api.Estoque;

public sealed class MaquinaService(IHttpClientFactory factory, EstoqueRepository repo)
{
    private readonly SemaphoreSlim porta = new(1,1);
    public async Task<EstadoEsp> LerEspAsync()
    {
        using var resposta=await factory.CreateClient("Esp32").GetAsync("api/status");
        resposta.EnsureSuccessStatusCode();
        var esp=await resposta.Content.ReadFromJsonAsync<EstadoEsp>();
        if(esp is null || esp.EstoqueProtocolo!=1 || esp.Ocupada is null ||
            esp.Estado is not ("ocioso" or "recebido" or "preparando" or "finalizado" or "erro" or "indeterminado"))
            throw new RegraException("Atualize o firmware: confirmação persistente de estoque indisponível.",502);
        return esp;
    }
    private async Task ConfirmarRecebimentoAsync(string id)
    {
        using var corpo=new StringContent(JsonSerializer.Serialize(new {pedidoId=id}),Encoding.UTF8,"application/json");
        using var r=await factory.CreateClient("Esp32").PostAsync("api/pedidos/confirmar-registro",corpo);
        r.EnsureSuccessStatusCode();
    }
    private async Task<EstadoEsp> SincronizarInternoAsync()
    {
        var esp=await LerEspAsync();
        if(!string.IsNullOrEmpty(esp.PedidoId))
        {
            if(esp.Receita is null || esp.Receita.Sabor is <1 or >5 || esp.Receita.WheyGramas is <0 or >30 ||
                esp.Receita.AguaMl is <100 or >500 || esp.Receita.LeiteNinhoGramas<0 || esp.Receita.LeiteNinhoGramas>esp.Receita.AguaMl/5)
                throw new RegraException("Confirmação da ESP contém receita inválida. Estoque preservado.",502);
            await repo.AplicarEstadoAsync(esp);
            // A transação já foi confirmada no MySQL antes de liberar a pendência na ESP.
            if(esp.SincronizacaoPendente && esp.Estado is "finalizado" or "erro")
            {
                await ConfirmarRecebimentoAsync(esp.PedidoId);
                esp=await LerEspAsync();
            }
            else if(esp.SincronizacaoPendente && esp.Estado=="indeterminado")
            {
                var salvo=(await repo.PedidosAsync()).FirstOrDefault(p=>p.Id==esp.PedidoId);
                if(salvo?.Estado=="encerrado_sem_baixa") { await ConfirmarRecebimentoAsync(esp.PedidoId); esp=await LerEspAsync(); }
            }
        }
        return esp;
    }
    public async Task<EstadoEsp> SincronizarAsync()
    {
        await porta.WaitAsync(); try { return await SincronizarInternoAsync(); } finally { porta.Release(); }
    }
    public async Task<object> StatusAsync()
    {
        await porta.WaitAsync();
        try {
            var esp=await SincronizarInternoAsync(); var pendente=await repo.TemPendenteAsync();
            return new { esp.PedidoId,esp.Origem,esp.Estado,esp.Ocupada,esp.Mensagem,esp.SincronizacaoPendente,
                bloqueada=pendente || esp.Ocupada==true || esp.SincronizacaoPendente,
                motivoBloqueio=pendente && esp.Ocupada!=true ? "Pedido sem resultado confirmado. Confira a administração." : null };
        } finally { porta.Release(); }
    }
    public async Task<object> EnviarAsync(string id,Receita receita)
    {
        await porta.WaitAsync();
        try {
            var esp=await SincronizarInternoAsync();
            if((esp.Ocupada==true || esp.SincronizacaoPendente) && esp.PedidoId!=id)
                throw new RegraException("Máquina ocupada ou aguardando sincronização.");
            var (pedido,novo)=await repo.RegistrarAsync(id,receita);
            if(!novo) return new { pedidoId=id, estado=pedido.Estado, mensagem="Pedido já registrado; não foi reenviado.",
                ocupada=pedido.Estado is "enviando" or "recebido" or "preparando" or "indeterminado", estoqueDescontado=pedido.EstoqueDescontado };
            // Não repetir POST depois de uma falha: a conclusão será reconciliada pelo ID.
            object payload=receita.Predefinicao is int p ? new {pedidoId=id,predefinicao=p} :
                new {pedidoId=id,wheyGramas=receita.WheyGramas,aguaMl=receita.AguaMl,leiteNinhoGramas=receita.LeiteNinhoGramas,sabor=receita.Sabor};
            using var corpo=new StringContent(JsonSerializer.Serialize(payload),Encoding.UTF8,"application/json");
            using var resposta=await factory.CreateClient("Esp32").PostAsync("api/pedidos",corpo);
            if(!resposta.IsSuccessStatusCode)
            {
                if((int)resposta.StatusCode is 400 or 409) await repo.RecusarAsync(id,"ESP recusou antes de executar.");
                throw new RegraException("Pedido recusado ou sem confirmação. Consulte a situação da máquina.",(int)resposta.StatusCode is 400 or 409 ? (int)resposta.StatusCode : 502);
            }
            var retorno=await resposta.Content.ReadFromJsonAsync<EstadoEsp>();
            if(retorno?.PedidoId!=id || retorno.EstoqueProtocolo!=1) throw new RegraException("Confirmação inesperada. Pedido mantido pendente.",502);
            // Um aceite NÃO altera saldo. Caso excepcional: a ESP já pode ter concluído.
            await SincronizarInternoAsync();
            return retorno;
        } finally { porta.Release(); }
    }
    public async Task AjustarAsync(int id,AjusteRequest req,string usuario)
    {
        await porta.WaitAsync();
        try {
            var esp=await SincronizarInternoAsync();
            if(esp.Ocupada==true || esp.SincronizacaoPendente) throw new RegraException("Máquina ocupada ou com resultado pendente.");
            // Bloqueia o início por botão durante o curto intervalo do ajuste administrativo.
            var token=Guid.NewGuid().ToString();
            using var body=new StringContent(JsonSerializer.Serialize(new {token}),Encoding.UTF8,"application/json");
            using var bloqueio=await factory.CreateClient("Esp32").PostAsync("api/manutencao",body);
            if(!bloqueio.IsSuccessStatusCode) throw new RegraException("Não foi possível bloquear a máquina para ajustar.");
            try { await repo.AjustarAsync(id,req,usuario); }
            finally {
                using var liberar=new StringContent(JsonSerializer.Serialize(new {token}),Encoding.UTF8,"application/json");
                using var liberacao=await factory.CreateClient("Esp32").PostAsync("api/manutencao/liberar",liberar);
                liberacao.EnsureSuccessStatusCode();
            }
        } finally { porta.Release(); }
    }
    public async Task EncerrarAsync(string id,string motivo)
    {
        await porta.WaitAsync();
        try {
            var esp=await SincronizarInternoAsync();
            if(esp.Ocupada==true || esp.Estado=="finalizado" && esp.PedidoId==id)
                throw new RegraException("Não é possível encerrar um preparo ativo ou já concluído.");
            if(esp.SincronizacaoPendente && (esp.PedidoId!=id || esp.Estado!="indeterminado"))
                throw new RegraException("Reconcilie primeiro o resultado pendente da ESP.");
            await repo.EncerrarSemBaixaAsync(id,motivo);
            if(esp.PedidoId==id && esp.Estado=="indeterminado") await ConfirmarRecebimentoAsync(id);
        } finally { porta.Release(); }
    }
}
public sealed class SincronizacaoWorker(MaquinaService maquina,ILogger<SincronizacaoWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        string? ultimoErro=null;
        while(!token.IsCancellationRequested)
        {
            try { await maquina.SincronizarAsync(); if(ultimoErro is not null) log.LogInformation("Sincronização com ESP restabelecida."); ultimoErro=null; }
            catch(Exception ex) when(!token.IsCancellationRequested)
            {
                if(ultimoErro!=ex.Message) log.LogWarning("Sincronização pendente: {Motivo}",ex.Message);
                ultimoErro=ex.Message;
            }
            try { await Task.Delay(2000,token); } catch(OperationCanceledException) { break; }
        }
    }
}
