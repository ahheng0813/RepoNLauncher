// Repo'N'Launcher's virtual Bluetooth devices, for emulators that have no Bluetooth
// radio of their own, such as LDPlayer.
//
// Copied from the "Virtual Bluetooth devices" window of Repo'N'Launcher. It wraps
// flutter_blue_plus: a scan also finds the virtual devices, and what the app does with
// those goes to the launcher. Every other device goes through Android's Bluetooth as
// before. It does nothing outside a debug build on Android, or while the launcher isn't
// there.
//
// To use it, call this in main(), right after WidgetsFlutterBinding.ensureInitialized():
//
//   VirtualBle.install();

import 'dart:async';
import 'dart:convert';
import 'dart:io';

import 'package:flutter/foundation.dart';
// It comes with flutter_blue_plus, which doesn't export it.
// ignore: depend_on_referenced_packages
import 'package:flutter_blue_plus_platform_interface/flutter_blue_plus_platform_interface.dart';

/// A device that's running in the launcher.
final class _Device {
  _Device(Map<String, dynamic> description)
    : id = DeviceIdentifier(description['id'] as String),
      name = description['name'] as String,
      services = description['services'] as List;

  final DeviceIdentifier id;
  final String name;
  final List services;
  bool connected = false;

  /// What the app has asked of it and waits for.
  final Map<int, Completer<List<int>>> requests = {};
}

final class VirtualBle extends FlutterBluePlusPlatform {
  VirtualBle._(this._real) {
    _real.onConnectionStateChanged.listen((response) {
      // Android gave up on a connection that was asked for just once.
      if (response.connectionState == BmConnectionStateEnum.disconnected &&
          _wanted[response.remoteId] == false) {
        _wanted.remove(response.remoteId);
      }
      _connection.add(response);
    });
    _real.onDiscoveredServices.listen(_discovered.add);
    _real.onMtuChanged.listen(_mtu.add);
    _real.onReadRssi.listen(_rssi.add);
    _real.onCharacteristicReceived.listen(_received.add);
    _real.onCharacteristicWritten.listen(_written.add);
    _real.onDescriptorWritten.listen(_descriptorWritten.add);
    _real.onScanResponse.listen((response) {
      // An emulator's own scan can fail for want of a radio; that mustn't end this one.
      if (response.success || _socket == null) _scan.add(response);
    });
    unawaited(_stayInTouch());
  }

  static const int _port = 47321;

  /// How the launcher's device addresses start.
  static const String _addressPrefix = 'C0:DE:B1:';
  static final Guid _cccd = Guid('2902');

  final FlutterBluePlusPlatform _real;

  final _connection = StreamController<BmConnectionStateResponse>.broadcast();
  final _discovered = StreamController<BmDiscoverServicesResult>.broadcast();
  final _mtu = StreamController<BmMtuChangedResponse>.broadcast();
  final _rssi = StreamController<BmReadRssiResult>.broadcast();
  final _received = StreamController<BmCharacteristicData>.broadcast();
  final _written = StreamController<BmCharacteristicData>.broadcast();
  final _descriptorWritten = StreamController<BmDescriptorData>.broadcast();
  final _scan = StreamController<BmScanResponse>.broadcast();

  Socket? _socket;
  final Map<DeviceIdentifier, _Device> _devices = {};

  /// Devices to connect to once they're there, as Android does, and whether to do that
  /// every time (auto-connect) or just once.
  final Map<DeviceIdentifier, bool> _wanted = {};
  Timer? _advertising;
  int _lastRequest = 0;

  static void install() {
    if (!kDebugMode || kIsWeb || !Platform.isAndroid) return;
    if (FlutterBluePlusPlatform.instance is VirtualBle) return;
    FlutterBluePlusPlatform.instance = VirtualBle._(
      FlutterBluePlusPlatform.instance,
    );
  }

  // ---------------------------------------------------------------------------
  // The launcher
  // ---------------------------------------------------------------------------

  Future<void> _stayInTouch() async {
    while (true) {
      try {
        final socket = await Socket.connect(
          InternetAddress.loopbackIPv4,
          _port,
          timeout: const Duration(seconds: 2),
        );
        socket.setOption(SocketOption.tcpNoDelay, true);
        // A write that fails is noticed by the reading below.
        unawaited(socket.done.then((_) {}, onError: (_) {}));
        _socket = socket;
        await socket
            .cast<List<int>>()
            .transform(utf8.decoder)
            .transform(const LineSplitter())
            .forEach(
              (line) => _onEvent(jsonDecode(line) as Map<String, dynamic>),
            );
        socket.destroy();
      } catch (_) {
        // None of the launcher's devices is started, or they have stopped.
      }
      _socket = null;
      _devices.keys.toList().forEach(_lose);
      await Future<void>.delayed(const Duration(seconds: 2));
    }
  }

  void _lose(DeviceIdentifier id) {
    final device = _devices.remove(id);
    if (device == null) return;
    for (final request in device.requests.values) {
      request.completeError(StateError('The virtual device has stopped'));
    }
    if (device.connected) {
      _disconnected(device, 'The virtual device has stopped');
    }
  }

  void _tell(DeviceIdentifier id, Map<String, dynamic> message) =>
      _socket?.write('${jsonEncode({...message, 'id': id.str})}\n');

  Future<List<int>> _ask(DeviceIdentifier id, Map<String, dynamic> message) {
    final device = _devices[id];
    if (device == null || !device.connected) {
      return Future.error(StateError('Not connected'));
    }
    final request = ++_lastRequest;
    final answer = device.requests[request] = Completer<List<int>>();
    _tell(id, {...message, 'request': request});
    return answer.future;
  }

  void _onEvent(Map<String, dynamic> event) {
    final id = DeviceIdentifier(event['id'] as String);
    if (event['event'] == 'device') {
      _devices[id] = _Device(event);
      if (_wanted.containsKey(id)) _tell(id, {'do': 'connect'});
      if (_wanted[id] == false) _wanted.remove(id);
      return;
    }
    final device = _devices[id];
    if (device == null) return;
    switch (event['event']) {
      case 'gone':
        _lose(id);
      case 'connected':
        device.connected = true;
        _connection.add(
          BmConnectionStateResponse(
            remoteId: id,
            connectionState: BmConnectionStateEnum.connected,
            disconnectReasonCode: null,
            disconnectReasonString: null,
          ),
        );
      case 'done':
        device.requests
            .remove(event['request'])
            ?.complete(_bytes(event['value'] as String? ?? ''));
      case 'notify':
        _received.add(
          _data(
            id,
            Guid(event['service'] as String),
            Guid(event['characteristic'] as String),
            _bytes(event['value'] as String),
          ),
        );
    }
  }

  void _disconnected(_Device device, String why) {
    device.connected = false;
    _connection.add(
      BmConnectionStateResponse(
        remoteId: device.id,
        connectionState: BmConnectionStateEnum.disconnected,
        disconnectReasonCode: 0,
        disconnectReasonString: why,
      ),
    );
  }

  static List<int> _bytes(String hex) => Uint8List.fromList([
    for (var i = 0; i + 1 < hex.length; i += 2)
      int.parse(hex.substring(i, i + 2), radix: 16),
  ]);

  static String _hex(List<int> bytes) =>
      bytes.map((b) => b.toRadixString(16).padLeft(2, '0')).join();

  BmCharacteristicData _data(
    DeviceIdentifier id,
    Guid service,
    Guid characteristic,
    List<int> value, {
    String? error,
  }) => BmCharacteristicData(
    remoteId: id,
    primaryServiceUuid: null,
    serviceUuid: service,
    characteristicUuid: characteristic,
    instanceId: 0,
    value: value,
    success: error == null,
    errorCode: error == null ? 0 : 1,
    errorString: error ?? '',
  );

  /// Whether this is one of the launcher's devices, and it's here. An Android Studio
  /// emulator finds the same device through its own Bluetooth, and it isn't here then.
  bool _isVirtual(DeviceIdentifier id) => _devices.containsKey(id);

  // ---------------------------------------------------------------------------
  // Scanning
  // ---------------------------------------------------------------------------

  @override
  Stream<BmScanResponse> get onScanResponse => _scan.stream;

  @override
  Future<bool> startScan(BmScanSettings request) async {
    _advertising?.cancel();
    _advertising = Timer.periodic(const Duration(milliseconds: 500), (_) {
      for (final device in _devices.values) {
        _advertise(device, request);
      }
    });
    try {
      return await _real.startScan(request);
    } catch (_) {
      if (_socket != null) return true;
      _advertising?.cancel();
      rethrow;
    }
  }

  @override
  Future<bool> stopScan(BmStopScanRequest request) {
    _advertising?.cancel();
    return _real.stopScan(request);
  }

  void _advertise(_Device device, BmScanSettings settings) {
    // A connected device doesn't advertise.
    if (device.connected) return;

    final name = device.name;
    final services = [
      for (final service in device.services) Guid(service['uuid'] as String),
    ];
    final hasFilter =
        settings.withServices.isNotEmpty ||
        settings.withRemoteIds.isNotEmpty ||
        settings.withNames.isNotEmpty ||
        settings.withKeywords.isNotEmpty ||
        settings.withMsd.isNotEmpty ||
        settings.withServiceData.isNotEmpty;
    final isWanted =
        !hasFilter ||
        settings.withServices.any(services.contains) ||
        settings.withRemoteIds.contains(device.id.str) ||
        settings.withNames.contains(name) ||
        settings.withKeywords.any(name.contains);
    if (!isWanted) return;

    _scan.add(
      BmScanResponse(
        advertisements: [
          BmScanAdvertisement(
            remoteId: device.id,
            platformName: name,
            advName: name,
            connectable: true,
            txPowerLevel: null,
            appearance: null,
            manufacturerData: {},
            serviceData: {},
            serviceUuids: services,
            rssi: -50,
          ),
        ],
        success: true,
        errorCode: 0,
        errorString: '',
      ),
    );
  }

  // ---------------------------------------------------------------------------
  // Connecting
  // ---------------------------------------------------------------------------

  @override
  Stream<BmConnectionStateResponse> get onConnectionStateChanged =>
      _connection.stream;

  @override
  Future<bool> connect(BmConnectRequest request) async {
    final id = request.remoteId;
    if (id.str.startsWith(_addressPrefix) &&
        (request.autoConnect || !_isVirtual(id))) {
      _wanted[id] = request.autoConnect;
    }
    if (!_isVirtual(id)) return _real.connect(request);
    if (_devices[id]!.connected) return false;
    _tell(id, {'do': 'connect'});
    return true;
  }

  @override
  Future<bool> disconnect(BmDisconnectRequest request) async {
    _wanted.remove(request.remoteId);
    if (!_isVirtual(request.remoteId)) return _real.disconnect(request);
    final device = _devices[request.remoteId]!;
    if (!device.connected) return false;
    _tell(device.id, {'do': 'disconnect'});
    _disconnected(device, 'Disconnected by the app');
    return true;
  }

  @override
  Stream<BmMtuChangedResponse> get onMtuChanged => _mtu.stream;

  @override
  Future<bool> requestMtu(BmMtuChangeRequest request) async {
    if (!_isVirtual(request.remoteId)) return _real.requestMtu(request);
    _mtu.add(
      BmMtuChangedResponse(remoteId: request.remoteId, mtu: request.mtu),
    );
    return true;
  }

  @override
  Stream<BmReadRssiResult> get onReadRssi => _rssi.stream;

  @override
  Future<bool> readRssi(BmReadRssiRequest request) async {
    if (!_isVirtual(request.remoteId)) return _real.readRssi(request);
    _rssi.add(
      BmReadRssiResult(
        remoteId: request.remoteId,
        rssi: -50,
        success: true,
        errorCode: 0,
        errorString: '',
      ),
    );
    return true;
  }

  @override
  Future<bool> requestConnectionPriority(BmConnectionPriorityRequest request) =>
      _isVirtual(request.remoteId)
      ? Future.value(true)
      : _real.requestConnectionPriority(request);

  @override
  Future<bool> setPreferredPhy(BmPreferredPhy request) =>
      _isVirtual(request.remoteId)
      ? Future.value(true)
      : _real.setPreferredPhy(request);

  @override
  Future<bool> clearGattCache(BmClearGattCacheRequest request) =>
      _isVirtual(request.remoteId)
      ? Future.value(true)
      : _real.clearGattCache(request);

  // ---------------------------------------------------------------------------
  // Services and characteristics
  // ---------------------------------------------------------------------------

  @override
  Stream<BmDiscoverServicesResult> get onDiscoveredServices =>
      _discovered.stream;

  @override
  Future<bool> discoverServices(BmDiscoverServicesRequest request) async {
    final id = request.remoteId;
    if (!_isVirtual(id)) return _real.discoverServices(request);

    final services = <BmBluetoothService>[];
    for (final service in _devices[id]!.services) {
      final serviceUuid = Guid(service['uuid'] as String);
      final characteristics = <BmBluetoothCharacteristic>[];
      for (final c in service['characteristics'] as List) {
        final uuid = Guid(c['uuid'] as String);
        final notify = c['notify'] as bool;
        characteristics.add(
          BmBluetoothCharacteristic(
            remoteId: id,
            primaryServiceUuid: null,
            serviceUuid: serviceUuid,
            characteristicUuid: uuid,
            instanceId: 0,
            descriptors: [
              if (notify)
                BmBluetoothDescriptor(
                  remoteId: id,
                  primaryServiceUuid: null,
                  serviceUuid: serviceUuid,
                  characteristicUuid: uuid,
                  instanceId: 0,
                  descriptorUuid: _cccd,
                ),
            ],
            properties: BmCharacteristicProperties(
              broadcast: false,
              read: c['read'] as bool,
              writeWithoutResponse: c['writeWithoutResponse'] as bool,
              write: c['write'] as bool,
              notify: notify,
              indicate: false,
              authenticatedSignedWrites: false,
              extendedProperties: false,
              notifyEncryptionRequired: false,
              indicateEncryptionRequired: false,
            ),
          ),
        );
      }
      services.add(
        BmBluetoothService(
          remoteId: id,
          primaryServiceUuid: null,
          serviceUuid: serviceUuid,
          characteristics: characteristics,
        ),
      );
    }
    _discovered.add(
      BmDiscoverServicesResult(
        remoteId: id,
        services: services,
        success: true,
        errorCode: 0,
        errorString: '',
      ),
    );
    return true;
  }

  @override
  Stream<BmCharacteristicData> get onCharacteristicReceived => _received.stream;

  @override
  Future<bool> readCharacteristic(BmReadCharacteristicRequest request) async {
    if (!_isVirtual(request.remoteId)) return _real.readCharacteristic(request);
    final (id, service, characteristic) = (
      request.remoteId,
      request.serviceUuid,
      request.characteristicUuid,
    );
    unawaited(
      _ask(id, {
        'do': 'read',
        'service': service.str128,
        'characteristic': characteristic.str128,
      }).then(
        (value) => _received.add(_data(id, service, characteristic, value)),
        onError: (Object e) =>
            _received.add(_data(id, service, characteristic, [], error: '$e')),
      ),
    );
    return true;
  }

  @override
  Stream<BmCharacteristicData> get onCharacteristicWritten => _written.stream;

  @override
  Future<bool> writeCharacteristic(BmWriteCharacteristicRequest request) async {
    if (!_isVirtual(request.remoteId)) {
      return _real.writeCharacteristic(request);
    }
    final (id, service, characteristic, value) = (
      request.remoteId,
      request.serviceUuid,
      request.characteristicUuid,
      request.value,
    );
    unawaited(
      _ask(id, {
        'do': 'write',
        'service': service.str128,
        'characteristic': characteristic.str128,
        'value': _hex(value),
        'withResponse': request.writeType == BmWriteType.withResponse,
      }).then(
        (_) => _written.add(_data(id, service, characteristic, value)),
        onError: (Object e) => _written.add(
          _data(id, service, characteristic, value, error: '$e'),
        ),
      ),
    );
    return true;
  }

  @override
  Stream<BmDescriptorData> get onDescriptorWritten => _descriptorWritten.stream;

  @override
  Future<bool> setNotifyValue(BmSetNotifyValueRequest request) async {
    if (!_isVirtual(request.remoteId)) return _real.setNotifyValue(request);
    _tell(request.remoteId, {
      'do': 'subscribe',
      'service': request.serviceUuid.str128,
      'characteristic': request.characteristicUuid.str128,
      'on': request.enable,
    });
    _descriptorWritten.add(
      BmDescriptorData(
        remoteId: request.remoteId,
        primaryServiceUuid: null,
        serviceUuid: request.serviceUuid,
        characteristicUuid: request.characteristicUuid,
        instanceId: request.instanceId,
        descriptorUuid: _cccd,
        value: [if (request.enable) 1 else 0, 0],
        success: true,
        errorCode: 0,
        errorString: '',
      ),
    );
    return true;
  }

  // ---------------------------------------------------------------------------
  // Android's Bluetooth only
  // ---------------------------------------------------------------------------

  @override
  Stream<BmBluetoothAdapterState> get onAdapterStateChanged =>
      _real.onAdapterStateChanged;

  @override
  Stream<BmBondStateResponse> get onBondStateChanged =>
      _real.onBondStateChanged;

  @override
  Stream<BmDescriptorData> get onDescriptorRead => _real.onDescriptorRead;

  @override
  Stream<BmDetachedFromEngineResponse> get onDetachedFromEngine =>
      _real.onDetachedFromEngine;

  @override
  Stream<BmNameChanged> get onNameChanged => _real.onNameChanged;

  @override
  Stream<BmBluetoothDevice> get onServicesReset => _real.onServicesReset;

  @override
  Stream<BmTurnOnResponse> get onTurnOnResponse => _real.onTurnOnResponse;

  @override
  Future<bool> createBond(BmCreateBondRequest request) =>
      _real.createBond(request);

  @override
  Future<BmBluetoothAdapterName> getAdapterName(
    BmBluetoothAdapterNameRequest request,
  ) => _real.getAdapterName(request);

  @override
  Future<BmBluetoothAdapterState> getAdapterState(
    BmBluetoothAdapterStateRequest request,
  ) => _real.getAdapterState(request);

  @override
  Future<BmBondStateResponse> getBondState(BmBondStateRequest request) =>
      _real.getBondState(request);

  @override
  Future<BmDevicesList> getBondedDevices(BmBondedDevicesRequest request) =>
      _real.getBondedDevices(request);

  @override
  Future<PhySupport> getPhySupport(PhySupportRequest request) =>
      _real.getPhySupport(request);

  @override
  Future<BmDevicesList> getSystemDevices(BmSystemDevicesRequest request) =>
      _real.getSystemDevices(request);

  @override
  Future<bool> isSupported(BmIsSupportedRequest request) =>
      _real.isSupported(request);

  @override
  Future<bool> readDescriptor(BmReadDescriptorRequest request) =>
      _real.readDescriptor(request);

  @override
  Future<bool> removeBond(BmRemoveBondRequest request) =>
      _real.removeBond(request);

  @override
  Future<bool> setLogLevel(BmSetLogLevelRequest request) =>
      _real.setLogLevel(request);

  @override
  Future<bool> setOptions(BmSetOptionsRequest request) =>
      _real.setOptions(request);

  @override
  Future<bool> turnOff(BmTurnOffRequest request) => _real.turnOff(request);

  @override
  Future<bool> turnOn(BmTurnOnRequest request) => _real.turnOn(request);

  @override
  Future<bool> writeDescriptor(BmWriteDescriptorRequest request) =>
      _real.writeDescriptor(request);
}
