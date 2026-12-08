#pragma once
#include <Arduino.h>
void setupWifi();
void processarWifi();
String receiveWifiRequest();
bool reservarPedidoLocal(int sinal);
void finalizarPedido(bool sucesso = true);
