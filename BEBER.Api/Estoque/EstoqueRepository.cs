using MySqlConnector;
using System.Text.Json;

namespace BEBER.Api.Estoque;

public sealed class EstoqueRepository(MySqlDataSource dataSource)
{
    private static MySqlCommand Cmd(MySqlConnection c, MySqlTransaction? t, string sql, params (string, object?)[] args)
    {
        var cmd = new MySqlCommand(sql, c, t);
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd;
    }
    private static async Task Bloquear(MySqlConnection c, MySqlTransaction t)
    {
        using var cmd = Cmd(c, t, "SELECT Id FROM OperacaoMaquina WHERE Id=1 FOR UPDATE");
        if (await cmd.ExecuteScalarAsync() is null) throw new InvalidOperationException("Execute database/001_estoque.sql.");
    }
    private static async Task Executar(MySqlConnection c, MySqlTransaction t, string sql, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, t, sql, args); await cmd.ExecuteNonQueryAsync();
    }
    private static PedidoSalvo LerPedido(MySqlDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2),
        JsonSerializer.Deserialize<Receita>(r.GetString(3), JsonConfig.Web)!, r.GetBoolean(4), r.GetDateTime(5),
        r.GetDateTime(6), r.IsDBNull(7) ? null : r.GetString(7));
    private const string Colunas = "Id,Origem,Estado,ReceitaJson,EstoqueDescontado,CriadoEm,AtualizadoEm,Observacao";
    private static async Task<PedidoSalvo?> Buscar(MySqlConnection c, MySqlTransaction? t, string id)
    {
        using var cmd = Cmd(c, t, $"SELECT {Colunas} FROM Pedido WHERE Id=@id", ("@id", id));
        using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? LerPedido(reader) : null;
    }
    private static async Task<bool> TemPendente(MySqlConnection c, MySqlTransaction? t)
    {
        using var cmd = Cmd(c, t, "SELECT COUNT(*) FROM Pedido WHERE Estado IN ('enviando','recebido','preparando','indeterminado')");
        return Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0;
    }
    public async Task<bool> TemPendenteAsync()
    {
        await using var c = await dataSource.OpenConnectionAsync(); return await TemPendente(c, null);
    }
    public async Task<List<Reservatorio>> ListarAsync()
    {
        await using var c = await dataSource.OpenConnectionAsync();
        using var cmd = Cmd(c, null, "SELECT Id,Nome,Unidade,Capacidade,Quantidade FROM Reservatorio ORDER BY Id");
        using var r = await cmd.ExecuteReaderAsync(); var result = new List<Reservatorio>();
        while (await r.ReadAsync()) result.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetDecimal(3), r.GetDecimal(4)));
        return result;
    }
    public async Task<List<PedidoSalvo>> PedidosAsync()
    {
        await using var c = await dataSource.OpenConnectionAsync();
        using var cmd = Cmd(c, null, $"SELECT {Colunas} FROM Pedido ORDER BY CriadoEm DESC,Id LIMIT 100");
        using var r = await cmd.ExecuteReaderAsync(); var result = new List<PedidoSalvo>();
        while (await r.ReadAsync()) result.Add(LerPedido(r)); return result;
    }
    public async Task<object> MovimentosAsync()
    {
        await using var c = await dataSource.OpenConnectionAsync();
        using var cmd = Cmd(c, null, "SELECT m.Id,r.Nome,m.Tipo,m.Quantidade,m.SaldoAnterior,m.SaldoPosterior,m.Motivo,m.Operador,m.CriadoEm,m.PedidoId FROM MovimentacaoEstoque m JOIN Reservatorio r ON r.Id=m.ReservatorioId ORDER BY m.Id DESC LIMIT 200");
        using var r = await cmd.ExecuteReaderAsync(); var result = new List<object>();
        while (await r.ReadAsync()) result.Add(new { id=r.GetInt64(0), reservatorio=r.GetString(1), tipo=r.GetString(2),
            quantidade=r.GetDecimal(3), saldoAnterior=r.GetDecimal(4), saldoPosterior=r.GetDecimal(5), motivo=r.GetString(6),
            operador=r.GetString(7), criadoEm=r.GetDateTime(8), pedidoId=r.IsDBNull(9)?null:r.GetString(9) });
        return result;
    }
    private static async Task Inserir(MySqlConnection c, MySqlTransaction t, string id, string origem, string estado, Receita receita)
    {
        await Executar(c,t,"INSERT INTO Pedido(Id,Origem,Estado,ReceitaJson) VALUES(@id,@o,@e,@r)",
            ("@id",id),("@o",origem),("@e",estado),("@r",JsonSerializer.Serialize(receita,JsonConfig.Web)));
        foreach(var item in receita.Itens().OrderBy(x=>x.Key))
            await Executar(c,t,"INSERT INTO PedidoItem VALUES(@id,@r,@q)",("@id",id),("@r",item.Key),("@q",item.Value));
    }
    // Não reserva nem desconta: apenas registra o pedido e verifica saldo.
    public async Task<(PedidoSalvo Pedido, bool Novo)> RegistrarAsync(string id, Receita receita)
    {
        await using var c = await dataSource.OpenConnectionAsync(); await using var t = await c.BeginTransactionAsync();
        await Bloquear(c,t);
        var anterior = await Buscar(c,t,id);
        if(anterior is not null)
        {
            if(anterior.Receita != receita) throw new RegraException("Identificador já usado com outra receita.");
            await t.CommitAsync(); return (anterior,false);
        }
        if(await TemPendente(c,t)) throw new RegraException("Existe um pedido em andamento ou sem confirmação. Confira o admin.");
        foreach(var item in receita.Itens())
        {
            using var cmd = Cmd(c,t,"SELECT Quantidade FROM Reservatorio WHERE Id=@id",("@id",item.Key));
            var saldo = await cmd.ExecuteScalarAsync();
            if(saldo is null || Convert.ToDecimal(saldo)<item.Value)
                throw new RegraException("Estoque insuficiente para essa receita. Solicite reabastecimento.");
        }
        await Inserir(c,t,id,"wifi","enviando",receita);
        var novo = (await Buscar(c,t,id))!; await t.CommitAsync(); return (novo,true);
    }
    public async Task RecusarAsync(string id, string motivo)
    {
        await using var c=await dataSource.OpenConnectionAsync(); await using var t=await c.BeginTransactionAsync(); await Bloquear(c,t);
        await Executar(c,t,"UPDATE Pedido SET Estado='recusado',Observacao=@m,AtualizadoEm=UTC_TIMESTAMP(6) WHERE Id=@id AND Estado='enviando'",("@m",motivo),("@id",id));
        await t.CommitAsync();
    }
    // Executado pelo serviço de sincronização, nunca a partir do JSON do navegador.
    public async Task AplicarEstadoAsync(EstadoEsp esp)
    {
        if(!Guid.TryParseExact(esp.PedidoId,"D",out var uuid) || esp.Receita is null) throw new RegraException("Pedido da ESP sem identificador/receita válidos.");
        var id=uuid.ToString();
        await using var c=await dataSource.OpenConnectionAsync(); await using var t=await c.BeginTransactionAsync(); await Bloquear(c,t);
        var salvo=await Buscar(c,t,id);
        if(salvo is null)
        {
            // Pedidos de botão podem chegar depois de a API voltar a funcionar.
            if(esp.Origem!="botao") throw new RegraException("Pedido Wi-Fi desconhecido. Não foi aplicado consumo.");
            await Inserir(c,t,id,"botao",esp.Estado!,esp.Receita); salvo=(await Buscar(c,t,id))!;
        }
        if(salvo.Receita != esp.Receita) throw new RegraException("A receita confirmada pela ESP diverge do pedido registrado. Estoque não alterado.");
        if(salvo.Estado=="encerrado_sem_baixa") { await t.CommitAsync(); return; }
        if(esp.Estado=="finalizado" && !salvo.EstoqueDescontado)
        {
            var divergencia=false;
            foreach(var item in salvo.Receita.Itens().OrderBy(x=>x.Key))
            {
                using var cmd=Cmd(c,t,"SELECT Quantidade FROM Reservatorio WHERE Id=@id FOR UPDATE",("@id",item.Key));
                var antes=Convert.ToDecimal(await cmd.ExecuteScalarAsync()); var depois=antes-item.Value;
                divergencia |= depois<0;
                await Executar(c,t,"UPDATE Reservatorio SET Quantidade=@q,AtualizadoEm=UTC_TIMESTAMP(6) WHERE Id=@id",("@q",depois),("@id",item.Key));
                await Movimento(c,t,item.Key,id,"consumo",-item.Value,antes,depois,"Conclusão confirmada pela ESP.","ESP");
            }
            await Executar(c,t,"UPDATE Pedido SET Estado='finalizado',EstoqueDescontado=TRUE,ConcluidoEm=UTC_TIMESTAMP(6),AtualizadoEm=UTC_TIMESTAMP(6),Observacao=@m WHERE Id=@id",
                ("@id",id),("@m",divergencia?"Divergência: consumo confirmado excedeu saldo registrado. Confira o estoque físico.":null));
        }
        else if(!salvo.EstoqueDescontado)
            await Executar(c,t,"UPDATE Pedido SET Estado=@e,AtualizadoEm=UTC_TIMESTAMP(6),Observacao=@m WHERE Id=@id",
                ("@e",esp.Estado),("@m",esp.Estado=="indeterminado"?"ESP reiniciou durante o pedido. Conferência física necessária.":null),("@id",id));
        await t.CommitAsync();
    }
    private static Task Movimento(MySqlConnection c,MySqlTransaction t,int reservatorio,string? pedido,string tipo,decimal delta,decimal antes,decimal depois,string motivo,string operador) =>
        Executar(c,t,"INSERT INTO MovimentacaoEstoque(ReservatorioId,PedidoId,Tipo,Quantidade,SaldoAnterior,SaldoPosterior,Motivo,Operador) VALUES(@r,@p,@t,@d,@a,@b,@m,@o)",
            ("@r",reservatorio),("@p",pedido),("@t",tipo),("@d",delta),("@a",antes),("@b",depois),("@m",motivo),("@o",operador));
    public async Task AjustarAsync(int id,AjusteRequest req,string operador)
    {
        if(string.IsNullOrWhiteSpace(req.Motivo) || req.Motivo.Length>300) throw new RegraException("Informe um motivo de até 300 caracteres.",400);
        await using var c=await dataSource.OpenConnectionAsync(); await using var t=await c.BeginTransactionAsync(); await Bloquear(c,t);
        if(await TemPendente(c,t)) throw new RegraException("Aguarde ou reconcilie os pedidos pendentes antes de ajustar o estoque.");
        using var cmd=Cmd(c,t,"SELECT Quantidade,Capacidade FROM Reservatorio WHERE Id=@id FOR UPDATE",("@id",id));
        decimal antes,capacidade;
        using(var reader=await cmd.ExecuteReaderAsync())
        {
            if(!await reader.ReadAsync()) throw new RegraException("Reservatório inexistente.",404);
            antes=reader.GetDecimal(0); capacidade=reader.GetDecimal(1);
        }
        var cap=req.Capacidade??capacidade;
        if(cap<=0 || cap>1000000 || decimal.Round(cap,3)!=cap) throw new RegraException("Capacidade deve ser positiva, até 1.000.000 e ter até três casas decimais.",400);
        if(req.Quantidade is decimal q && (q<0 || q>1000000 || decimal.Round(q,3)!=q)) throw new RegraException("Quantidade inválida.",400);
        var depois=req.Acao switch {
            "adicionar" when req.Quantidade.HasValue => antes+req.Quantidade.Value,
            "definir" when req.Quantidade.HasValue => req.Quantidade.Value,
            "cheio" => cap,
            "capacidade" => antes,
            _ => throw new RegraException("Ação ou quantidade inválida.",400)
        };
        if(depois<0 || depois>cap) throw new RegraException("O saldo ajustado deve estar entre zero e a capacidade.",400);
        await Executar(c,t,"UPDATE Reservatorio SET Quantidade=@q,Capacidade=@c,AtualizadoEm=UTC_TIMESTAMP(6) WHERE Id=@id",("@q",depois),("@c",cap),("@id",id));
        await Movimento(c,t,id,null,req.Acao,depois-antes,antes,depois,$"{req.Motivo} [capacidade: {capacidade} → {cap}]",operador);
        await t.CommitAsync();
    }
    public async Task EncerrarSemBaixaAsync(string id,string motivo)
    {
        if(string.IsNullOrWhiteSpace(motivo) || motivo.Length>300) throw new RegraException("Informe o motivo da conferência física.",400);
        await using var c=await dataSource.OpenConnectionAsync(); await using var t=await c.BeginTransactionAsync(); await Bloquear(c,t);
        var p=await Buscar(c,t,id)??throw new RegraException("Pedido inexistente.",404);
        if(p.EstoqueDescontado || p.Estado=="finalizado") throw new RegraException("Pedido já concluído não pode ser encerrado sem baixa.");
        await Executar(c,t,"UPDATE Pedido SET Estado='encerrado_sem_baixa',Observacao=@m,AtualizadoEm=UTC_TIMESTAMP(6) WHERE Id=@id",("@id",id),("@m",motivo));
        await t.CommitAsync();
    }
}
