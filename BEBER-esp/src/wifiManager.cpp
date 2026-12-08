#include "wifiManager.hpp"
#include "wifiConfig.hpp"
#include "estoqueConfig.hpp"
#include <WiFi.h>
#include <WebServer.h>
#include <ArduinoJson.h>
#include <Preferences.h>
#include <esp_system.h>
#include <freertos/FreeRTOS.h>
#include <freertos/semphr.h>
#include <freertos/task.h>

namespace {
    WebServer servidor(80);
    Preferences memoria;
    SemaphoreHandle_t trava=nullptr;
    String pedidoPendente, ultimoCorpo, pedidoId, origem;
    String estado="ocioso", mensagem="Máquina disponível.";
    String tokenManutencao;
    unsigned long inicioManutencao=0;
    bool ocupada=false, sincronizacaoPendente=false, memoriaOk=false;
    int whey=0, agua=0, leite=0, sabor=0, predefinicao=0;
    struct Guarda {
        Guarda() { xSemaphoreTake(trava,portMAX_DELAY); }
        ~Guarda() { xSemaphoreGive(trava); }
    };
    bool manutencao() {
        if(!tokenManutencao.isEmpty() && millis()-inicioManutencao>=60000) tokenManutencao="";
        return !tokenManutencao.isEmpty();
    }
    void receitaJson(JsonObject r) {
        r["wheyGramas"]=whey; r["aguaMl"]=agua;
        r["leiteNinhoGramas"]=leite; r["sabor"]=sabor;
        if(predefinicao>0) r["predefinicao"]=predefinicao;
    }
    // Somente mudanças de pedido/resultado são gravadas; consultas não desgastam a flash.
    bool persistir() {
        if(!memoriaOk) return false;
        JsonDocument d;
        d["pedidoId"]=pedidoId; d["origem"]=origem; d["estado"]=estado;
        d["mensagem"]=mensagem; d["ocupada"]=ocupada;
        d["sincronizacaoPendente"]=sincronizacaoPendente;
        d["ultimoCorpo"]=ultimoCorpo;
        receitaJson(d["receita"].to<JsonObject>());
        String json; serializeJson(d,json);
        return memoria.putString("pedido",json)>0;
    }
    void falhaPersistencia() {
        ocupada=true; estado="indeterminado"; sincronizacaoPendente=true;
        mensagem="Falha ao persistir o pedido. Não será iniciada nova rotina; confira a memória da ESP.";
    }
    String statusJson() {
        JsonDocument d;
        { Guarda g;
          d["estoqueProtocolo"]=1; d["pedidoId"]=pedidoId; d["origem"]=origem;
          d["estado"]=estado; d["ocupada"]=ocupada || manutencao();
          d["sincronizacaoPendente"]=sincronizacaoPendente;
          d["mensagem"]=manutencao()?"Ajuste administrativo em andamento.":mensagem;
          if(!pedidoId.isEmpty()) receitaJson(d["receita"].to<JsonObject>());
        }
        String json; serializeJson(d,json); return json;
    }
    void erro(int codigo,const char* texto) {
        JsonDocument d; d["mensagem"]=texto;
        String json; serializeJson(d,json); servidor.send(codigo,"application/json",json);
    }
    bool autorizado() {
        if(strlen(BEBER_DEVICE_KEY)<24 || servidor.header("X-BEBER-Key")!=BEBER_DEVICE_KEY) {
            erro(401,"Chave da API inválida."); return false;
        }
        return true;
    }
    void parametrosPredefinidos(int id,int& w,int& a,int& l,int& s) {
        // Espelha SEM ALTERAR as seis receitas existentes no receiver.cpp.
        w=30; a=id==6?220:300; l=id==6?0:25; s=id==6?3:id;
    }
    void receberPedidoHttp() {
        if(!autorizado()) return;
        String corpo=servidor.arg("plain"); JsonDocument d;
        if(corpo.isEmpty() || corpo.length()>1024 || deserializeJson(d,corpo)) { erro(400,"JSON inválido."); return; }
        if(!d["pedidoId"].is<const char*>()) { erro(400,"Identificador ausente."); return; }
        String novoId=d["pedidoId"].as<String>();
        if(novoId.length()!=36) { erro(400,"Identificador inválido."); return; }
        int w,a,l,s,p=0;
        JsonDocument n; n["pedidoId"]=novoId;
        if(!d["predefinicao"].isNull()) {
            if(!d["predefinicao"].is<int>()) { erro(400,"Predefinição inválida."); return; }
            p=d["predefinicao"].as<int>();
            if(p<1 || p>6) { erro(400,"Predefinição inválida."); return; }
            parametrosPredefinidos(p,w,a,l,s); n["predefinicao"]=p;
        } else {
            if(!d["wheyGramas"].is<int>() || !d["aguaMl"].is<int>() || !d["leiteNinhoGramas"].is<int>() || !d["sabor"].is<int>()) {
                erro(400,"Campos ausentes ou inválidos."); return;
            }
            w=d["wheyGramas"]; a=d["aguaMl"]; l=d["leiteNinhoGramas"]; s=d["sabor"];
            if(a<100 || a>500 || w<0 || w>30 || w>a/10 || l<0 || l>a/5 || s<1 || s>5) {
                erro(400,"Receita fora dos limites."); return;
            }
            n["wheyGramas"]=w; n["aguaMl"]=a; n["leiteNinhoGramas"]=l; n["sabor"]=s;
        }
        String canonico; serializeJson(n,canonico);
        int codigo=202;
        { Guarda g;
          if(novoId==pedidoId) { codigo=canonico==ultimoCorpo?200:409; }
          else if(ocupada || sincronizacaoPendente || manutencao() || !memoriaOk) codigo=409;
          else {
              pedidoId=novoId; origem="wifi"; ultimoCorpo=canonico;
              whey=w; agua=a; leite=l; sabor=s; predefinicao=p;
              ocupada=true; estado="recebido"; mensagem="Pedido recebido; estoque ainda não descontado.";
              if(persistir()) pedidoPendente=canonico;
              else { falhaPersistencia(); codigo=503; }
          }
        }
        if(codigo==409) { erro(409,"Máquina ocupada, manutenção ou resultado aguardando registro na API."); return; }
        if(codigo==503) { erro(503,"Não foi possível persistir o pedido. Confira a ESP."); return; }
        servidor.send(codigo,"application/json",statusJson());
    }
    void confirmarRegistro() {
        if(!autorizado()) return;
        JsonDocument d;
        if(deserializeJson(d,servidor.arg("plain"))) { erro(400,"JSON inválido."); return; }
        bool ok=false;
        { Guarda g;
          if(d["pedidoId"].as<String>()==pedidoId && !ocupada &&
              (estado=="finalizado" || estado=="erro" || estado=="indeterminado")) {
              bool anterior=sincronizacaoPendente;
              sincronizacaoPendente=false;
              ok=persistir();
              if(!ok) sincronizacaoPendente=anterior;
          }
        }
        if(!ok) { erro(409,"Resultado não pode ser liberado ou persistência falhou."); return; }
        servidor.send(200,"application/json",statusJson());
    }
    void atenderRede(void*) {
        bool iniciado=false, conectadoAntes=false;
        for(;;) {
            bool conectado=WiFi.status()==WL_CONNECTED;
            if(conectado) {
                if(!conectadoAntes) { Serial.print("ESP conectada. IP: "); Serial.println(WiFi.localIP()); }
                if(!iniciado) { servidor.begin(); iniciado=true; }
                servidor.handleClient();
            }
            conectadoAntes=conectado; vTaskDelay(pdMS_TO_TICKS(10));
        }
    }
}
void setupWifi() {
    trava=xSemaphoreCreateMutex();
    if(!trava) { Serial.println("Falha ao criar mutex."); return; }
    memoriaOk=memoria.begin("beber-estoque",false);
    if(memoriaOk) {
        String salvo=memoria.getString("pedido","");
        JsonDocument d;
        if(!salvo.isEmpty()) {
            if(deserializeJson(d,salvo)) { memoriaOk=false; falhaPersistencia(); }
            else {
                pedidoId=d["pedidoId"].as<String>(); origem=d["origem"].as<String>();
                estado=d["estado"].as<String>(); mensagem=d["mensagem"].as<String>();
                ocupada=d["ocupada"]|false; sincronizacaoPendente=d["sincronizacaoPendente"]|false;
                ultimoCorpo=d["ultimoCorpo"].as<String>();
                whey=d["receita"]["wheyGramas"]|0; agua=d["receita"]["aguaMl"]|0;
                leite=d["receita"]["leiteNinhoGramas"]|0; sabor=d["receita"]["sabor"]|0;
                predefinicao=d["receita"]["predefinicao"]|0;
                if(ocupada || estado=="recebido" || estado=="preparando") {
                    ocupada=false; estado="indeterminado"; sincronizacaoPendente=true;
                    mensagem="ESP reiniciou durante o pedido. Não houve confirmação de conclusão; confira o admin.";
                    if(!persistir()) falhaPersistencia();
                }
            }
        }
    } else falhaPersistencia();
    const char* headers[]={"X-BEBER-Key"}; servidor.collectHeaders(headers,1);
    servidor.on("/api/status",HTTP_GET,[](){ servidor.send(200,"application/json",statusJson()); });
    servidor.on("/api/pedidos",HTTP_POST,receberPedidoHttp);
    servidor.on("/api/pedidos/confirmar-registro",HTTP_POST,confirmarRegistro);
    servidor.on("/api/manutencao",HTTP_POST,[](){
        if(!autorizado()) return;
        JsonDocument d; if(deserializeJson(d,servidor.arg("plain"))) {erro(400,"JSON inválido.");return;}
        String token=d["token"].as<String>(); bool ok=false;
        { Guarda g;
          if(token.length()==36 && !ocupada && !sincronizacaoPendente && (!manutencao() || tokenManutencao==token)) {
              tokenManutencao=token; inicioManutencao=millis(); ok=true;
          }
        }
        if(!ok) {erro(409,"Máquina indisponível para manutenção.");return;}
        servidor.send(200,"application/json","{\"ok\":true}");
    });
    servidor.on("/api/manutencao/liberar",HTTP_POST,[](){
        if(!autorizado()) return;
        JsonDocument d; if(deserializeJson(d,servidor.arg("plain"))) {erro(400,"JSON inválido.");return;}
        bool ok=false;
        { Guarda g; if(tokenManutencao==d["token"].as<String>()) {tokenManutencao="";ok=true;} }
        if(!ok) {erro(409,"Token de manutenção inválido.");return;}
        servidor.send(200,"application/json","{\"ok\":true}");
    });
    WiFi.mode(WIFI_STA); WiFi.setAutoReconnect(true); WiFi.begin(WIFI_SSID,WIFI_PASSWORD);
    if(xTaskCreate(atenderRede,"BEBER-HTTP",12288,nullptr,1,nullptr)!=pdPASS) Serial.println("Falha ao iniciar HTTP.");
}
void processarWifi() {}
String receiveWifiRequest() {
    if(!trava) return "";
    Guarda g;
    if(pedidoPendente.isEmpty()) return "";
    estado="preparando"; mensagem="Preparando. A rotina pode estar aguardando o copo.";
    if(!persistir()) { pedidoPendente=""; falhaPersistencia(); return ""; }
    String pedido=pedidoPendente; pedidoPendente=""; return pedido;
}
bool reservarPedidoLocal(int sinal) {
    if(!trava || sinal<10 || sinal>60 || sinal%10!=0) return false;
    Guarda g;
    if(ocupada || sincronizacaoPendente || manutencao() || !memoriaOk) return false;
    char id[37]; snprintf(id,sizeof(id),"%08lx-%04x-4%03x-8%03x-%08lx%04x",
        (unsigned long)esp_random(),unsigned(esp_random()&0xffff),unsigned(esp_random()&0xfff),
        unsigned(esp_random()&0xfff),(unsigned long)esp_random(),unsigned(esp_random()&0xffff));
    pedidoId=id; origem="botao"; ultimoCorpo=""; predefinicao=sinal/10;
    parametrosPredefinidos(predefinicao,whey,agua,leite,sabor);
    ocupada=true; estado="preparando"; mensagem="Pedido iniciado pelo botão. Posicione o copo.";
    if(!persistir()) {falhaPersistencia(); return false;}
    return true;
}
void finalizarPedido(bool sucesso) {
    if(!trava) return;
    Guarda g;
    ocupada=false; sincronizacaoPendente=true;
    estado=sucesso?"finalizado":"erro";
    mensagem=sucesso?"Rotina concluída. Aguardando registro do estoque na API.":"Pedido com erro. Estoque não descontado.";
    if(!persistir()) falhaPersistencia();
}
