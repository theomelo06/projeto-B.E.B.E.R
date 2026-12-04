using BEBER.Api.Classes;
using BEBER.Api.Estoque;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.FileProviders;
using MySqlConnector;
using System.Security.Claims;
using System.Threading.RateLimiting;

var builder=WebApplication.CreateBuilder(args);
var conexao=builder.Configuration.GetConnectionString("BEBER")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:BEBER (consulte README-ESTOQUE.md).");
var usuario=builder.Configuration["Admin:Usuario"]??"admin";
var senhaHash=builder.Configuration["Admin:SenhaHash"];
var senha=builder.Configuration["Admin:Senha"];
if(string.IsNullOrWhiteSpace(senhaHash) && (senha is null || senha.Length<12))
    throw new InvalidOperationException("Configure Admin:Senha com ao menos 12 caracteres ou Admin:SenhaHash.");
var hasher=new PasswordHasher<string>();
senhaHash ??= hasher.HashPassword(usuario,senha!);

var connectionOptions=new MySqlConnectionStringBuilder(conexao) { GuidFormat=MySqlGuidFormat.None, DefaultCommandTimeout=5 };
builder.Services.AddSingleton(new MySqlDataSourceBuilder(connectionOptions.ConnectionString).Build());
builder.Services.AddSingleton<EstoqueRepository>();
builder.Services.AddSingleton<MaquinaService>();
builder.Services.AddHostedService<SincronizacaoWorker>();
builder.Services.AddHttpClient("Esp32",c=> {
    c.BaseAddress=new Uri(builder.Configuration["Esp32:BaseUrl"]??throw new InvalidOperationException("Configure Esp32:BaseUrl."));
    c.Timeout=TimeSpan.FromSeconds(5);
    var chave=builder.Configuration["Esp32:Chave"];
    if(string.IsNullOrWhiteSpace(chave) || chave.Length<24) throw new InvalidOperationException("Configure Esp32:Chave com ao menos 24 caracteres, igual à da ESP.");
    c.DefaultRequestHeaders.Add("X-BEBER-Key",chave);
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o=> {
    o.Cookie.Name="BEBER.Admin"; o.Cookie.HttpOnly=true; o.Cookie.SameSite=SameSiteMode.Strict;
    o.Cookie.SecurePolicy=CookieSecurePolicy.SameAsRequest;
    o.ExpireTimeSpan=TimeSpan.FromHours(2); o.SlidingExpiration=false;
    o.Events.OnRedirectToLogin=c=>{c.Response.StatusCode=401;return Task.CompletedTask;};
    o.Events.OnRedirectToAccessDenied=c=>{c.Response.StatusCode=403;return Task.CompletedTask;};
});
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(o=> {
    o.RejectionStatusCode=429;
    o.AddPolicy("login",context=>RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString()??"local",
        _=>new FixedWindowRateLimiterOptions { PermitLimit=5,Window=TimeSpan.FromMinutes(1),QueueLimit=0 }));
});
var app=builder.Build();
app.Use(async (ctx,next)=> {
    ctx.Response.Headers.CacheControl="no-store";
    ctx.Response.Headers["X-Content-Type-Options"]="nosniff";
    ctx.Response.Headers["Content-Security-Policy"]="default-src 'self'; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    // Header não simples + ausência de CORS e SameSite: operações administrativas protegidas de CSRF.
    if(ctx.Request.Path.StartsWithSegments("/api/admin") && ctx.Request.Method!="GET" &&
       ctx.Request.Headers["X-BEBER-Client"]!="admin") {
        ctx.Response.StatusCode=403; await ctx.Response.WriteAsJsonAsync(new {mensagem="Requisição administrativa inválida."}); return;
    }
    try { await next(); }
    catch(RegraException e) { ctx.Response.StatusCode=e.Status; await ctx.Response.WriteAsJsonAsync(new {mensagem=e.Message,podeTerSidoAceito=true}); }
    catch(Exception e) when(e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or MySqlException) {
        app.Logger.LogWarning("Operação indisponível: {Tipo}",e.GetType().Name);
        ctx.Response.StatusCode=503;
        await ctx.Response.WriteAsJsonAsync(new {mensagem="Não foi possível confirmar a operação. Confira a conexão com MySQL/ESP e consulte o pedido antes de reenviar.",podeTerSidoAceito=true});
    }
});
app.UseRateLimiter(); app.UseAuthentication(); app.UseAuthorization();
var front=Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath,"..","BEBER-front"));
app.MapGet("/admin",()=>Results.Redirect("/admin.html"));
app.UseFileServer(new FileServerOptions { FileProvider=new PhysicalFileProvider(front),EnableDefaultFiles=true });
app.MapGet("/api/status",()=>Results.Ok(new {mensagem="BEBER API está funcionando."}));
app.MapGet("/api/receitas-predefinidas",()=>Results.Ok(ReceitasPredefinidas.Todas));
app.MapGet("/api/estoque",async(EstoqueRepository repo)=>Results.Ok(await repo.ListarAsync()));
app.MapGet("/api/maquina/status",async(MaquinaService maquina)=>Results.Ok(await maquina.StatusAsync()));
app.MapPost("/api/receita-personalizada",async(ReceitaRequest r,MaquinaService maquina)=> {
    var receita=new ReceitaPersonalizadaRequest(r.WheyGramas,r.AguaMl,r.LeiteNinhoGramas,r.Sabor);
    try { receita.Confere(); } catch(ArgumentException e) { return Results.BadRequest(new {mensagem=e.Message,podeTerSidoAceito=false}); }
    if(!Guid.TryParseExact(r.PedidoId,"D",out var id)) return Results.BadRequest(new {mensagem="Identificador inválido.",podeTerSidoAceito=false});
    return Results.Json(await maquina.EnviarAsync(id.ToString(),new(r.WheyGramas,r.AguaMl,r.LeiteNinhoGramas,(int)r.Sabor)),statusCode:202);
});
app.MapPost("/api/receitas-predefinidas/{id:int}/pedidos",async(int id,PedidoPredefinido r,MaquinaService maquina)=> {
    if(!Guid.TryParseExact(r.PedidoId,"D",out var uuid)) return Results.BadRequest(new {mensagem="Identificador inválido.",podeTerSidoAceito=false});
    return Results.Json(await maquina.EnviarAsync(uuid.ToString(),Receita.Predefinida(id)),statusCode:202);
});
app.MapPost("/api/admin/login",async(LoginRequest r,HttpContext ctx)=> {
    if(r.Usuario!=usuario || string.IsNullOrEmpty(r.Senha) || r.Senha.Length>256 || hasher.VerifyHashedPassword(usuario,senhaHash,r.Senha)==PasswordVerificationResult.Failed)
        return Results.Json(new {mensagem="Usuário ou senha incorretos."},statusCode:401);
    var identity=new ClaimsIdentity(new[]{new Claim(ClaimTypes.Name,usuario)},CookieAuthenticationDefaults.AuthenticationScheme);
    await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,new ClaimsPrincipal(identity));
    return Results.Ok(new {usuario});
}).RequireRateLimiting("login");
var admin=app.MapGroup("/api/admin").RequireAuthorization();
admin.MapGet("/sessao",(HttpContext ctx)=>Results.Ok(new {usuario=ctx.User.Identity!.Name}));
admin.MapPost("/logout",async(HttpContext ctx)=> {await ctx.SignOutAsync();return Results.Ok();});
admin.MapGet("/estoque",async(EstoqueRepository r)=>Results.Ok(await r.ListarAsync()));
admin.MapGet("/pedidos",async(EstoqueRepository r)=>Results.Ok(await r.PedidosAsync()));
admin.MapGet("/movimentacoes",async(EstoqueRepository r)=>Results.Ok(await r.MovimentosAsync()));
admin.MapPost("/reservatorios/{id:int}/ajustar",async(int id,AjusteRequest r,MaquinaService maquina,HttpContext ctx)=> {
    await maquina.AjustarAsync(id,r,ctx.User.Identity!.Name!);return Results.Ok(new {mensagem="Estoque atualizado e movimentação registrada."});
});
admin.MapPost("/pedidos/{id}/encerrar-sem-baixa",async(string id,EncerrarRequest r,MaquinaService maquina)=> {
    await maquina.EncerrarAsync(id,r.Motivo);return Results.Ok(new {mensagem="Pedido encerrado sem consumo automático. Confira perdas e registre ajuste manual, se necessário."});
});
app.Run();
